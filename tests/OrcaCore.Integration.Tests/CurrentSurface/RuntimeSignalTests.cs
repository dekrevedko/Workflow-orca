using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

// Duplicate counters carry only the mode, so isolate this process-wide listener.
[CollectionDefinition(nameof(RuntimeSignalTests), DisableParallelization = true)]
[Collection(nameof(RuntimeSignalTests))]
public sealed class RuntimeSignalTests
{
    [Theory]
    [InlineData("success", 1, 1, 0)]
    [InlineData("throw", 1, 0, 1)]
    [InlineData("return", 1, 0, 1)]
    [InlineData("deadline", 1, 0, 1)]
    [InlineData("timeout", 1, 0, 1)]
    [InlineData("delayed", 1, 1, 0)]
    [InlineData("recover", 3, 1, 0)]
    [InlineData("exhaust", 3, 0, 1)]
    [InlineData("items", 2, 2, 0)]
    public async Task Issue125_EphemeralReportsLogicalOutcomesAndAttemptSpans(
        string mode, int attempts, int completed, int failed)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var services = new ServiceCollection();
        var post = new Post(mode);
        services.AddSingleton(post);
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            TransientPools = []
        });
        using var provider = services.BuildServiceProvider();
        var id = DefinitionId.New();
        var start = Workflow.Ephemeral<int>(id, DefinitionVersion.Initial).Init<int>(x => x);
        var flow = mode switch
        {
            "delayed" => start.Delay(TimeSpan.FromMilliseconds(50)).Then<Post>().End(s => s.Value).Build(),
            "items" => start.ForEach<int, int, int>(_ => new[] { 1, 2 }, ForEachOptions.Create(2, 1),
                i => i.Item, b => b.Then<Post>().Return(s => s.Value)).WhenAll((s, _) => s.Value).End(s => s.Value).Build(),
            "recover" or "exhaust" => start.Then<Post>().WithRetry(3).End(s => s.Value).Build(),
            "deadline" => start.CompleteWithin(TimeSpan.FromMilliseconds(500)).Then<Post>().End(s => s.Value).Build(),
            "timeout" => start.Then<Post>().WithStepTimeout(TimeSpan.FromMilliseconds(150)).End(s => s.Value).Build(),
            _ => start.Then<Post>().End(s => s.Value).Build()
        };
        var handle = provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        using var signals = new Signals(OrcaCoreDiagnostics.EphemeralSourceName);
        var instance = (await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("post"), ct)).GetHandleOrThrow();
        if (failed == 0) Assert.Equal(1, await instance.WaitForOutputAsync(ct));
        else await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () => await instance.WaitForOutputAsync(ct));

        Assert.Equal(completed, signals.Count(OrcaCoreMetrics.StepsCompleted));
        Assert.Equal(failed, signals.Count(OrcaCoreMetrics.StepsFailed));
        Assert.Equal(completed + failed, signals.Readings.Count(r => r.Name == OrcaCoreMetrics.StepsDuration));
        Assert.All(signals.Readings, r =>
        {
            Assert.Equal("ephemeral", r.Tags[OrcaCoreDiagnostics.ExecutionModeKey]);
            Assert.Equal(id.ToString(), r.Tags[OrcaCoreDiagnostics.DefinitionIdKey]);
            Assert.NotEmpty(Assert.IsType<string>(r.Tags[OrcaCoreDiagnostics.StepPathKey]));
            Assert.Equal(r.Name == OrcaCoreMetrics.StepsFailed, r.Tags.ContainsKey(OrcaCoreDiagnostics.ErrorKindKey));
            if (r.Name == OrcaCoreMetrics.StepsFailed)
                Assert.Equal(mode switch
                {
                    "timeout" => nameof(StepAttemptTimeoutException),
                    "deadline" => nameof(WorkflowDeadlineExceededException),
                    _ => "StepFailed"
                }, r.Tags[OrcaCoreDiagnostics.ErrorKindKey]);
            Assert.DoesNotContain(OrcaCoreDiagnostics.InstanceIdKey, r.Tags.Keys);
            Assert.DoesNotContain(OrcaCoreDiagnostics.StepOperationIdKey, r.Tags.Keys);
            Assert.True(r.Value >= 0);
        });
        Assert.Equal(attempts, signals.Spans.Count);
        Assert.Equal(attempts - completed, signals.Spans.Count(a => a.Status == ActivityStatusCode.Error));
        Assert.Equal(post.TraceIds.ToArray(), signals.Spans.Select(a => a.SpanId).ToArray());
        Assert.All(signals.Spans, a =>
        {
            Assert.Equal("ephemeral", a.GetTagItem(OrcaCoreDiagnostics.ExecutionModeKey));
            Assert.Equal(id.ToString(), a.GetTagItem(OrcaCoreDiagnostics.DefinitionIdKey));
            Assert.Equal(instance.InstanceId.ToString(), a.GetTagItem(OrcaCoreDiagnostics.InstanceIdKey));
            Assert.NotEmpty(Assert.IsType<string>(a.GetTagItem(OrcaCoreDiagnostics.StepPathKey)));
            Assert.NotEmpty(Assert.IsType<string>(a.GetTagItem(OrcaCoreDiagnostics.StepOperationIdKey)));
            Assert.InRange(Assert.IsType<int>(a.GetTagItem(OrcaCoreDiagnostics.StepAttemptKey)), 1, attempts);
            Assert.DoesNotContain("sensitive details", a.StatusDescription ?? "", StringComparison.Ordinal);
        });
    }

    [Fact]
    public Task Issue125_InMemoryCountsOnlyDuplicateAdmissions() => CountDuplicateAdmissionsAsync(false);

    [Fact]
    [Trait("Container", "PostgreSql")]
    public Task Issue125_PostgreSqlCountsOnlyDuplicateAdmissions() => CountDuplicateAdmissionsAsync(true);

    private static async Task CountDuplicateAdmissionsAsync(bool postgres)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await using var db = postgres ? new PostgreSqlBuilder("postgres:17-alpine").Build() : null;
        if (db is not null) await db.StartAsync(ct);
        var builder = Host.CreateEmptyApplicationBuilder(null);
        if (db is null) builder.Services.AddOrcaCoreInMemoryDurableProvider();
        else
        {
            builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        }
        var id = DefinitionId.New();
        var payment = WorkflowEventContract<int>.Create(EventName.Create("payment"), EventContractVersion.Initial);
        var receiptSignal = WorkflowEventContract.Create(EventName.Create("receipt"), EventContractVersion.Initial);
        builder.Services.AddOrcaCoreEventReader(receiptSignal);
        var key = CorrelationId.Create("order");
        var flow = Workflow.Durable<int>(id, DefinitionVersion.Initial).Init<int>(s => s)
            .Wait(payment, _ => key).End(s => s.Value).Build();
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
        using var host = builder.Build();
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("order"), ct)).GetHandleOrThrow();
        var ingress = host.Services.GetRequiredService<IWorkflowEventIngress>();
        WorkflowInboundEvent<int> Paid(int amount) => WorkflowInboundEvent<int>.Create(payment, EventId.Create("paid"),
            key, null, DateTimeOffset.UnixEpoch, new WorkflowEventRoute.Correlation(id), amount);
        using var signals = new Signals(OrcaCoreDiagnostics.DurableSourceName);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(Paid(125), ct));
        Assert.Equal(1, await instance.WaitForOutputAsync(ct));
        for (var i = 0; i < 4; i++)
            Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(Paid(125), ct));
        Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(await ingress.AcceptAsync(Paid(900), ct));
        Assert.Equal(4, signals.Count(OrcaCoreMetrics.InboxDuplicates));

        // Concurrent acceptance can observe the duplicate in the provider commit
        // instead of the prior-event lookup. No active wait consumes this message.
        var receipt = WorkflowInboundEvent.Create(
            receiptSignal,
            EventId.Create("receipt"), key, null, DateTimeOffset.UnixEpoch, new WorkflowEventRoute.Correlation(id));
        var admissions = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ingress.AcceptAsync(receipt, ct).AsTask()));
        Assert.Single(admissions.OfType<WorkflowEventAcceptanceResult.Accepted>());
        Assert.Equal(5, admissions.OfType<WorkflowEventAcceptanceResult.Duplicate>().Count());
        await host.StopAsync(ct);
        Assert.Equal(9, signals.Count(OrcaCoreMetrics.InboxDuplicates));
        Assert.All(signals.Readings, r =>
        {
            var tag = Assert.Single(r.Tags);
            Assert.Equal(OrcaCoreDiagnostics.ExecutionModeKey, tag.Key);
            Assert.Equal("durable", tag.Value);
        });
    }

    private sealed class Rejection() : OrcaCoreException("LIMIT-001", "sensitive details");

    private sealed class Post(string mode) : IStep<int>
    {
        internal ConcurrentQueue<ActivitySpanId> TraceIds { get; } = new();
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            TraceIds.Enqueue(Activity.Current?.SpanId ?? default);
            if (mode == "return") return new StepResult.Failed(new Rejection());
            if (mode is "timeout" or "deadline") await Task.Delay(Timeout.InfiniteTimeSpan, context.TimeProvider, token);
            if (mode is "throw" or "exhaust" || mode == "recover" && context.Execution.AttemptNumber < 3)
                throw new IOException("sensitive details");
            return new StepResult.Completed();
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }

    private sealed class Signals : IDisposable
    {
        private readonly MeterListener meter = new();
        private readonly ActivityListener activity;
        internal ConcurrentQueue<Activity> Spans { get; } = new();
        internal ConcurrentQueue<(string Name, double Value, Dictionary<string, object?> Tags)> Readings { get; } = new();
        internal double Count(string name) => Readings.Where(r => r.Name == name).Sum(r => r.Value);

        internal Signals(string source)
        {
            meter.InstrumentPublished = (i, listener) =>
            {
                if (i.Meter.Name == source && i.Name is OrcaCoreMetrics.StepsCompleted or OrcaCoreMetrics.StepsFailed
                    or OrcaCoreMetrics.StepsDuration or OrcaCoreMetrics.InboxDuplicates)
                    listener.EnableMeasurementEvents(i);
            };
            meter.SetMeasurementEventCallback<long>((i, value, tags, _) =>
                Readings.Enqueue((i.Name, value, tags.ToArray().ToDictionary())));
            meter.SetMeasurementEventCallback<double>((i, value, tags, _) =>
                Readings.Enqueue((i.Name, value, tags.ToArray().ToDictionary())));
            meter.Start();
            activity = new ActivityListener
            {
                ShouldListenTo = s => s.Name == source,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a => { if (a.OperationName == OrcaCoreDiagnostics.StepExecuteActivity) Spans.Enqueue(a); }
            };
            ActivitySource.AddActivityListener(activity);
        }

        public void Dispose()
        {
            activity.Dispose();
            meter.Dispose();
        }
    }
}
