using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ContinuationDrainTests
{
    [Fact]
    [Trait("AC", "AC-651")]
    public async Task StopReleasesClaimWaitingBehindRecoveryWithoutStartingItsBody()
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        var clock = new Clock();
        var step = new HeldStep();
        var observer = new ClaimObserver();
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Then<HeldStep>().End().Build();
        var registrations = new ServiceCollection();
        registrations.AddSingleton<TimeProvider>(clock);
        registrations.AddSingleton(step);
        registrations.AddOrcaCoreInMemoryDurableProvider();
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("drain"), Pools = [] }
        }).AddWorkflow(definition);
        registrations.AddSingleton(sp => new DurableContinuationPump(
            sp.GetRequiredService<IWorkflowOutboxStore>(), sp.GetRequiredService<DurableWorkflowRuntime>(),
            sp.GetRequiredService<DurableCommandProcessor>(), clock, maxDegreeOfParallelism: 1, observer: observer));
        await using var services = registrations.BuildServiceProvider();
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var outbox = services.GetRequiredService<IWorkflowOutboxStore>();
        EventStoreCertificationTests.SetClaimClock(outbox, clock.GetUtcNow);
        var seed = new DurableWorkflowRuntime(services.GetRequiredService<DurableCommandProcessor>(),
            services.GetRequiredService<DurableDefinitionRegistry>(), clock, new DurableDriverBudget(1, TimeSpan.FromSeconds(30)));
        async Task<InstanceId> Admit(int value) => (await seed.StartOrGetAsync<int, int>(
            $"drain-{value}", definition.DefinitionId, definition.DefinitionVersion, value, token)).InstanceId;
        OutboxClaimRequest Request() => new(100, clock.GetUtcNow(), TimeSpan.FromMinutes(5))
            { Capabilities = seed.Capabilities, KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };

        // Leave one admitted workflow behind a long delivery lease. Only the
        // independent expiry scan can occupy the sole worker with this body.
        var first = await Admit(1);
        var held = await outbox.ClaimAsync(Request(), token);
        Assert.NotEmpty(held);
        Assert.All(held, row => Assert.Equal(first, DurableContinuationSignal.Deserialize(row.Payload).InstanceId));
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(first.Value,
            (row, now) => row.Take(Guid.NewGuid(), "drain", now, InstanceControl.None), token));
        clock.Inner.Advance(TimeSpan.FromSeconds(30));
        Assert.Contains(grant.Instance, await authority.DiscoverExpiredAsync(10, token));

        var service = Assert.Single(services.GetServices<IHostedService>(),
            s => s.GetType().Name == "OrcaCoreContinuationPumpHostedService");
        await service.StartAsync(token);
        Task? stop = null;
        try
        {
            await clock.Started.Task.WaitAsync(token);
            Assert.Empty(step.Entries);
            clock.Inner.Advance(TimeSpan.FromSeconds(5));
            await step.Entered.Task.WaitAsync(token);
            Assert.False(observer.Claimed.Task.IsCompleted);
            var second = await Admit(2);
            var before = (await store.LoadCheckpointAsync(second, token)).Value;
            // Each instance receives one turn at a time. Walk a complete
            // rotation to identify all wakes, including those behind the first.
            var pending = new Dictionary<OutboxRecordId, OutboxWrite>();
            while (true)
            {
                var row = Assert.Single(await outbox.ClaimAsync(Request(), token));
                Assert.Equal(second, DurableContinuationSignal.Deserialize(row.Payload).InstanceId);
                Assert.True(await outbox.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, token));
                var repeated = pending.ContainsKey(row.OutboxRecordId);
                pending[row.OutboxRecordId] = row;
                if (repeated) break;
                Assert.True(pending.Count < 100);
            }
            clock.Delivery.Advance(TimeSpan.FromSeconds(1));
            await observer.Claimed.Task.WaitAsync(token);
            var live = new List<OutboxWrite>();
            foreach (var row in pending.Values)
                if ((await outbox.GetStateAsync(row.OutboxRecordId, token)).Value == OutboxRecordState.Claimed)
                    live.Add(row);
            var heldByPump = Assert.Single(live);

            // Stop closes admission while delivery is waiting. Do not advance
            // the drain clock. The recovery worker may finish its current turn.
            stop = service.StopAsync(token);
            await clock.Draining.Task.WaitAsync(token);
            Assert.False(stop.IsCompleted);
            step.Release.TrySetResult();
            await stop.WaitAsync(token);
            Assert.Equal(new[] { 1 }, step.Entries);
            Assert.Equal(WorkflowInstanceStatus.Completed, (await store.LoadCheckpointAsync(first, token)).Value.Status);
            var after = (await store.LoadCheckpointAsync(second, token)).Value;
            Assert.Equal(before.StreamVersion, after.StreamVersion);
            Assert.Equal(before.Payload, after.Payload);
            foreach (var row in pending.Values)
                Assert.Equal(OutboxRecordState.Retryable, (await outbox.GetStateAsync(row.OutboxRecordId, token)).Value);
            while (pending.Count != 0)
            {
                var reclaimed = Assert.Single(await outbox.ClaimAsync(Request(), token));
                Assert.True(pending.Remove(reclaimed.OutboxRecordId, out var row));
                Assert.Equal(row.DispatchAttempt + (row == heldByPump ? 2 : 1), reclaimed.DispatchAttempt);
                Assert.Equal(row.Payload, reclaimed.Payload);
                Assert.True(await outbox.ReleaseAsync(reclaimed.OutboxRecordId, reclaimed.DispatchAttempt, token));
            }
        }
        finally
        {
            step.Release.TrySetResult();
            await (stop ?? service.StopAsync(token)).WaitAsync(token);
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class HeldStep : IStep<int>
    {
        internal readonly ConcurrentQueue<int> Entries = new();
        internal readonly TaskCompletionSource Entered = Signal();
        internal readonly TaskCompletionSource Release = Signal();
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Entries.Enqueue(context.State);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new StepResult.Completed();
        }
    }

    private sealed class Clock : TimeProvider
    {
        // Do not race the delivery tick against setup of the second instance.
        internal readonly FakeTimeProvider Inner = new();
        internal readonly FakeTimeProvider Delivery = new();
        internal readonly TaskCompletionSource Started = Signal();
        internal readonly TaskCompletionSource Draining = Signal();
        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var delivery = period == TimeSpan.FromSeconds(1);
            var timer = (delivery ? Delivery : Inner).CreateTimer(callback, state, dueTime, period);
            if (delivery) Started.TrySetResult();
            if (dueTime == TimeSpan.FromSeconds(25) && period == Timeout.InfiniteTimeSpan) Draining.TrySetResult();
            return timer;
        }
    }

    private sealed class ClaimObserver : IDurableDriverObserver
    {
        internal readonly TaskCompletionSource Claimed = Signal();
        public ValueTask OnContinuationStartedAsync(DurableContinuationObservation observation, CancellationToken token)
        {
            Claimed.TrySetResult();
            return ValueTask.CompletedTask;
        }
        public ValueTask OnSegmentCompletedAsync(DurableDriverSegmentObservation observation, CancellationToken token) =>
            ValueTask.CompletedTask;
    }
}
