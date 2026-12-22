using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-690")]
public sealed class InMemoryContinuationPolicyTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(9)]
    [Trait("AC", "DR-AC-027")]
    public async Task ReplacementUsesTheRecordedDueTime(int failures)
    {
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = root.GetRequiredService<IWorkflowEventStore>();
        await ContinuationPolicyCertification.VerifyAsync(() =>
            new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            failures, TestContext.Current.CancellationToken);
    }
}

public static class ContinuationPolicyCertification
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Provider = ProviderNativeFaultCertification.Now;
        internal TimeSpan Skew;
        public override DateTimeOffset GetUtcNow() => Provider + Skew;
    }

    private sealed class Body : IStep<string>
    {
        internal int Calls;
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Fixture(IWorkflowEventStore store) : IProviderCertificationFixture
    {
        public IWorkflowEventStore EventStore => store;
        public IWorkflowInboxStore InboxStore => (IWorkflowInboxStore)store;
        public IWorkflowStartIdempotencyStore StartIdempotencyStore => (IWorkflowStartIdempotencyStore)store;
        public IWorkflowOutboxStore OutboxStore => (IWorkflowOutboxStore)store;
        public IWorkflowProjectionStore ProjectionStore => (IWorkflowProjectionStore)store;
    }

    public static async Task VerifyAsync(Func<IServiceCollection> create, int failures, CancellationToken token)
    {
        var clock = new Clock();
        var body = new Body();
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => value).Then<Body>().End().Build();
        var commits = new List<ProviderCommitBatch>();
        async Task<ServiceProvider> Build(int threshold, int commands = 64)
        {
            var services = create();
            var registration = services.Single(d => d.ServiceType == typeof(IWorkflowEventStore));
            services.Replace(ServiceDescriptor.Singleton<IWorkflowEventStore>(sp =>
            {
                var inner = (IWorkflowEventStore)(registration.ImplementationInstance ?? registration.ImplementationFactory!(sp));
                return new DurableHandoffPortProbe(new Fixture(inner))
                {
                    Inner = inner,
                    Append = async (batch, ct) =>
                    {
                        if (batch.Events.Any(item => item is WorkflowStepCompletedEvent))
                            throw new IOException("Uncommitted step result.");
                        var saved = await inner.AppendAsync(batch, ct);
                        if (saved.IsSuccess) commits.Add(batch);
                        return saved;
                    }
                };
            }));
            services.AddSingleton<TimeProvider>(clock).AddSingleton(body);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("retry"), Pools = [] },
                OperatingPolicy = new()
                {
                    MaxCommandsPerSegment = commands,
                    ContinuationMaxDriveAttemptsBeforePark = threshold,
                    ContinuationInitialFailureBackoff = TimeSpan.FromSeconds(3)
                }
            }).AddWorkflow(definition);
            var root = services.BuildServiceProvider();
            EventStoreCertificationTests.SetClaimClock(root.GetRequiredService<IWorkflowOutboxStore>(), () => clock.Provider);
            foreach (var initializer in root.GetServices<IHostedService>().Where(s =>
                         s.GetType().Assembly.GetName().Name!.StartsWith("OrcaCore.Providers.", StringComparison.Ordinal)))
                await initializer.StartAsync(token);
            return root;
        }

        await using var seed = await Build(5, 1);
        var start = await seed.GetRequiredService<DurableWorkflowRuntime>().StartOrGetAsync<string, string>(
            Guid.NewGuid().ToString(), definition.DefinitionId, definition.DefinitionVersion, "payload", token);
        var id = start.InstanceId;
        Assert.Equal(0, body.Calls);
        var initial = commits.SelectMany(b => b.OutboxRecords).Where(r => r.Kind == OutboxKinds.Continue).ToArray();
        Assert.True(initial.Length >= 2);
        var request = new OutboxClaimRequest(8, default, TimeSpan.FromMinutes(1));
        var operations = seed.GetRequiredService<IWorkflowOperationalStore>();
        var scoped = Assert.IsAssignableFrom<IHostedOperatorStatistics>(operations);
        var observedAt = clock.Provider.AddMinutes(2);
        var shortRequest = new WorkflowOperatorStatisticsRequest(observedAt, TimeSpan.FromMinutes(1));
        await operations.RefreshStuckStateAsync(shortRequest, token);
        var longObservation = await scoped.ObserveAsync(new(observedAt, TimeSpan.FromMinutes(3)), token);
        Assert.DoesNotContain(longObservation.StuckGroups, g => g.DefinitionId == definition.DefinitionId);
        var shortObservation = await scoped.ObserveAsync(shortRequest, token);
        Assert.Equal(1, Assert.Single(shortObservation.StuckGroups, g => g.DefinitionId == definition.DefinitionId).Count);
        Assert.Equal(longObservation.Pressure.StuckInstanceCount + 1, shortObservation.Pressure.StuckInstanceCount);
        Assert.Contains((await operations.GetOperatorStatisticsAsync(token)).StuckGroups,
            g => g.DefinitionId == definition.DefinitionId);
        var due = clock.Provider;
        int[] delays = [3, 6, 12, 24, 48, 60, 60, 60];
        for (var ordinal = 1; ordinal <= failures; ordinal++)
        {
            // Replace the worker between attempts. Lower the threshold below the
            // recorded streak or raise it just before the former quarantine point.
            var limit = failures switch { 3 => ordinal == 3 ? 2 : 5, 9 => ordinal < 5 ? 5 : 9, _ => failures };
            await using var worker = await Build(limit);
            var pump = worker.GetRequiredService<DurableContinuationPump>();
            var runtime = worker.GetRequiredService<DurableWorkflowRuntime>();
            var store = worker.GetRequiredService<IWorkflowEventStore>();
            Task<IReadOnlyList<WorkflowEvent>> History() => store.LoadTailAsync(new(id), StreamVersion.Empty, token);
            if (ordinal > 1)
            {
                clock.Provider = due.AddMilliseconds(-1);
                clock.Skew = TimeSpan.FromHours(1);
                Assert.Equal(0, await pump.PumpOnceAsync(request, token));
                var tooEarly = await runtime.DriveAsync(id, token);
                Assert.Equal(DurableSegmentOutcome.BudgetExhausted, tooEarly.Outcome);
                Assert.False(tooEarly.CommittedProgress);
                Assert.Equal(ordinal - 1, body.Calls);
                Assert.Empty((await History()).OfType<WorkflowParkedEvent>());
            }
            clock.Provider = due;
            clock.Skew = TimeSpan.FromHours(-1);
            Assert.Equal(0, await pump.PumpOnceAsync(request, token));
            Assert.Equal(ordinal, body.Calls);
            var history = await History();
            var recorded = history.OfType<WorkflowContinuationAttemptFailedEvent>().ToArray();
            if (ordinal == failures)
            {
                var parked = Assert.Single(history.OfType<WorkflowParkedEvent>());
                Assert.Equal(clock.Provider, parked.OccurredAt);
                Assert.Equal(ordinal, parked.FailedAttemptCount);
                Assert.Equal(DurableParkReason.Poison, parked.Reason);
                Assert.NotNull(parked.PositionStreamVersion);
                Assert.False(string.IsNullOrWhiteSpace(parked.ErrorSummary));
                Assert.Equal(ordinal - 1, recorded.Length);
                await using var replacement = await Build(int.MaxValue);
                await replacement.GetRequiredService<DurableContinuationPump>().PumpOnceAsync(request, token);
                Assert.Equal(ordinal, body.Calls);
                Assert.Single((await History()).OfType<WorkflowParkedEvent>());
                return;
            }
            Assert.Equal(ordinal, recorded.Length);
            Assert.Equal(clock.Provider, recorded[^1].OccurredAt);
            Assert.Equal(ordinal, recorded[^1].AttemptCount);
            due = clock.Provider.AddSeconds(delays[ordinal - 1]);
            Assert.Equal(due, recorded[^1].NextEligibleAt);
            if (ordinal == 1)
            {
                var outbox = worker.GetRequiredService<IWorkflowOutboxStore>();
                foreach (var row in initial)
                    Assert.Equal(OutboxRecordState.Retryable, (await outbox.GetStateAsync(row.OutboxRecordId, token)).Value);
            }
        }
    }
}
