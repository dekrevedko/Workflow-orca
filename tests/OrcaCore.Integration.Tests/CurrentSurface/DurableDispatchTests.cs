using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class DurableDispatchTests
{
    [Fact]
    public Task Issue88_ReplayDuringBusinessStepRecoversSameOwner() => ExerciseAsync(88);

    [Fact]
    public Task Issue99_BlockedStartDoesNotBlockUnrelatedStartOrCompletedReplay() => ExerciseAsync(99);

    [Fact]
    [Trait("AC", "AC-647")]
    public Task Issue103_SlowHealthyStepDoesNotReenterOrRecordPumpFailures() => ExerciseAsync(103);

    [Fact]
    public Task Issue93_BlockedItemOutlivesContinuationBackoffWithoutPoison() => ExerciseAsync(93);

    [Fact]
    public Task Issue97_SynchronousPrefixDoesNotHoldLogicalTimeout() => ExerciseAsync(97);

    [Fact]
    public Task Issue100_OneThrottleSlotCannotChangeTimeoutToWaiting() => ExerciseAsync(100);

    private static async Task ExerciseAsync(int issue)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = deadline.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var blocked = new Posting(issue == 97);
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n);
        var expiry = issue is 97 or 100;
        var flow = issue == 93
            ? start.ForEach<int, int, int>(_ => new[] { 1, 2, 3, 4 }, ForEachOptions.Create(4, 1), i => i.Item,
                b => b.Then<Posting>().Return(s => s.Value)).WhenAll((s, _) => s.Value).End(s => s.Value).Build()
            : (expiry ? start.Then<Posting>().WithStepTimeout(TimeSpan.FromSeconds(2)) : start.Then<Posting>())
                .End(s => s.Value).Build();
        var fast = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).End(s => s.Value).Build();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(blocked);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new()
            {
                MaxConcurrentExecutionPathsPerInstance = 2,
                StepThrottles = issue == 100 ? [StepExecutionThrottle.For<Posting>(1)] : []
            },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("dispatch"), Pools = [] }
        }).AddWorkflow(flow).AddWorkflow(fast);
        using var host = builder.Build();
        await host.StartAsync(ct);
        var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var slow = registry.GetRequiredHandle(flow.Reference);
        var quick = registry.GetRequiredHandle(fast.Reference);
        var key = StartIdempotencyKey.Create("slow");
        var cached = StartIdempotencyKey.Create("cached");
        var prior = (await quick.StartOrGetAsync(2, cached, ct)).GetHandleOrThrow();
        Assert.Equal(2, await prior.WaitForOutputAsync(ct));
        var running = Task.Run(async () => (await slow.StartOrGetAsync(1, key, ct)).GetHandleOrThrow(), ct);
        InstanceId? replayed = null;
        try
        {
            await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            if (issue is 88 or 99)
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(2));
                if (issue == 88)
                    replayed = (await slow.StartOrGetAsync(1, key, budget.Token)).GetHandleOrThrow().InstanceId;
                else
                {
                    var repeated = (await quick.StartOrGetAsync(2, cached, budget.Token)).GetHandleOrThrow();
                    Assert.Equal(prior.InstanceId, repeated.InstanceId);
                    var other = await quick.StartOrGetAsync(3, StartIdempotencyKey.Create("other"), budget.Token);
                    Assert.Equal(3, await other.WaitForOutputAsync(budget.Token));
                }
            }
            else if (expiry)
            {
                var timed = await running.WaitAsync(TimeSpan.FromSeconds(6), ct);
                var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () =>
                    await timed.WaitForOutputAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(4), ct));
                Assert.Equal("WF-STEP-TIMEOUT", error.Failure?.Code);
                Assert.True(blocked.Token.IsCancellationRequested);
            }
            else await Task.Delay(TimeSpan.FromSeconds(issue == 93 ? 19 : 3), TimeProvider.System, ct);
        }
        finally
        {
            blocked.Release.TrySetResult();
        }

        var instance = await running.WaitAsync(ct);
        if (replayed is not null) Assert.Equal(replayed, instance.InstanceId);
        if (!expiry) Assert.Equal(1, await instance.WaitForOutputAsync(ct));
        await host.StopAsync(ct);
        var events = await host.Services.GetRequiredService<IWorkflowEventStore>()
            .LoadTailAsync(new WorkflowStreamId(instance.InstanceId), StreamVersion.Empty, ct);
        Assert.Empty(events.OfType<WorkflowContinuationAttemptFailedEvent>());
        Assert.Empty(events.OfType<WorkflowParkedEvent>());
        Assert.Equal(issue == 93 ? new[] { 1, 2, 3, 4 } : new[] { 1 }, blocked.Entries.ToArray());
    }

    [Fact]
    public Task Issue96_FixedDelayEndsBeforeRetryAttemptStarts() => TimedAsync(false);

    [Fact]
    public Task Issue117_RecoveredSiblingsEachEnterOnFirstAttempt() => TimedAsync(true);

    private static async Task TimedAsync(bool siblings)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var trace = new TracedStep(!siblings);
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        var flow = siblings
            ? start.Delay(TimeSpan.FromMilliseconds(250))
                .ForEach<int, int, int>(_ => new[] { 1, 2, 3, 4 }, ForEachOptions.Create(4, 4), i => i.Item,
                    b => b.Then<TracedStep>().WithRetry(3).WithStepTimeout(TimeSpan.FromMilliseconds(2400)).Return(s => s.Value))
                .WhenAllOutcomes((_, results) => results.OfType<ForEachItemOutcome<int>.Succeeded>().Sum(r => r.Result))
                .End(s => s.Value).Build()
            : start.Then<TracedStep>().WithRetry(3, TimeSpan.FromMilliseconds(200))
                .WithStepTimeout(TimeSpan.FromMilliseconds(350)).End(s => s.Value).Build();
        IHost Worker()
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(trace);
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
            builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("timed"), Pools = [] }
            }).AddWorkflow(flow);
            return builder.Build();
        }
        using var first = Worker();
        await first.StartAsync(ct);
        var handle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await handle.StartOrGetAsync(10, StartIdempotencyKey.Create("timed"), ct)).GetHandleOrThrow();
        Assert.Equal(10, await instance.WaitForOutputAsync(ct));
        await first.StopAsync(ct);
        using var second = Worker();
        await second.StartAsync(ct);
        var restored = await second.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(flow.Reference).GetInstanceAsync(instance.InstanceId, ct);
        Assert.Equal(10, await restored.WaitForOutputAsync(ct));
        await second.StopAsync(ct);
        Assert.Equal(siblings ? new[] { "1/1", "2/1", "3/1", "4/1" } : new[] { "10/1", "10/2" },
            trace.Entries.Order().ToArray());
    }

    private sealed class TracedStep(bool failFirst) : IStep<int>
    {
        internal readonly ConcurrentQueue<string> Entries = new();
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Entries.Enqueue($"{context.State}/{context.Execution.AttemptNumber}");
            if (failFirst && context.Execution.AttemptNumber == 1) throw new IOException("retry");
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Posting(bool synchronous) : IStep<int>
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<int> Entries = new();
        internal CancellationToken Token { get; private set; }
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Entries.Enqueue(context.State);
            Token = token;
            Entered.TrySetResult();
            if (synchronous) Release.Task.GetAwaiter().GetResult();
            else await Release.Task;
            return new StepResult.Completed();
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
