using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Tests.Support;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableContinuationSchedulingTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FirstCall = TimeSpan.FromMilliseconds(10);

    [Theory]
    [InlineData(false, 40)]
    [InlineData(false, 0)]
    [InlineData(true, 40)]
    [InlineData(true, 0)]
    [Trait("AC", "AC-676")]
    public async Task DueRetry_EntersInOneVisitWhileAnotherKeyIsBlocked(bool recover, int backoffMs)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        watchdog.CancelAfter(TimeSpan.FromSeconds(20));
        var token = watchdog.Token;
        var clock = new FakeTimeProvider();
        using var store = new DurableTestStore(clock);
        var authority = (IInstanceAuthorityStore)store.Events;
        var blocker = new Blocker();
        var lookup = new Lookup(store, clock);
        using var services = new ServiceCollection().AddSingleton(blocker).AddSingleton(lookup).BuildServiceProvider();
        var registry = new DurableDefinitionRegistry(services)
        {
            Contracts = new DurableContractBindings(store.ContractCatalog, []), Partition = "default"
        };
        var processor = new DurableCommandProcessor(store.Events) { Definitions = registry, DeadlineClock = TimeProvider.System };
        var runtime = new DurableWorkflowRuntime(processor, registry, clock, projectionStore: store);
        var pump = new DurableContinuationPump(store, runtime, processor, clock, maxDegreeOfParallelism: 2);
        var slow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Then<Blocker>().End().Build();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        // With zero backoff the timer must wake the FIRST attempt. Its failure needs a new admission.
        if (backoffMs == 0) flow.Delay(TimeSpan.FromMilliseconds(200));
        var retry = flow.Then<Lookup>().WithRetry(2, TimeSpan.FromMilliseconds(backoffMs))
            .WithStepTimeout(Timeout).End(s => s.Value).Build();
        runtime.RegisterDefinition(slow);
        runtime.RegisterDefinition(retry);
        OutboxClaimRequest Claim() => new(8, clock.GetUtcNow(), Lease)
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue), Capabilities = runtime.Capabilities
        };
        Task<int> Turn() => pump.PumpOnceAsync(Claim(), token);
        var startTime = clock.GetUtcNow();
        var id = (await runtime.StartOrGetAsync<int, int>("lookup", retry.DefinitionId, retry.DefinitionVersion, 42, token)).InstanceId;
        Task<IReadOnlyList<WorkflowEvent>> History() => store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        var timer = Assert.Single((await History()).OfType<WorkflowTimerScheduledEvent>());
        Assert.Equal(startTime.AddMilliseconds(backoffMs == 0 ? 200 : 50), timer.FireAt);
        // Drain old start/admission signals so only the actual timer successor can be claimed.
        while (await Turn() != 0) { }
        Assert.Equal(backoffMs == 0 ? 0 : 1, lookup.Entries.Count);
        Assert.Empty(await DurableTimerDelivery.ClaimAsync(store.TimerScheduler, 1, Lease, token));

        async Task FireAsync()
        {
            clock.Advance(timer.FireAt - clock.GetUtcNow());
            var due = Assert.Single(await DurableTimerDelivery.ClaimAsync(store.TimerScheduler, 1, Lease, token));
            Assert.Equal(timer.TimerId, due.Command.TimerId);
            Assert.Equal(DurableCommandOutcome.Committed, (await processor.ProcessAsync(due.Command, token)).Outcome);
            Assert.True(await due.CompleteAsync(token));
            var fired = Assert.Single((await History()).OfType<WorkflowTimerFiredEvent>());
            Assert.Equal(timer.TimerId, fired.TimerId);
            Assert.Equal(timer.FireAt, fired.OccurredAt);
        }

        OutboxWrite? held = null;
        ExecutionGrant? lost = null;
        var tick = TimeSpan.FromSeconds(1);
        if (recover)
        {
            await FireAsync();
            held = Assert.Single(await store.ClaimAsync(Claim(), token));
            Assert.Equal(id.Value, held.WorkerInstanceId);
            Assert.Equal(timer.FireAt, DurableContinuationSignal.Deserialize(held.Payload).OccurredAt);
            (lost, var until) = await authority.UpdateAuthorityAsync(id.Value, (row, now) =>
                (row.Take(Guid.NewGuid(), "default", now, InstanceControl.None, driving: true), row.Until), token);
            Assert.NotNull(lost);
            // Keep the sibling's own grant live when the lost grant expires.
            clock.Advance(until - clock.GetUtcNow() - tick);
        }

        var input = DurableStartInput.Capture(0);
        var sibling = (await new DurableStartService(processor).StartOrGetAsync(new StartOrGetRequest(
            "slow", slow.DefinitionId, slow.DefinitionVersion, slow.DefinitionFingerprint.Value,
            input.Fingerprint.Value, input.Payload, clock.GetUtcNow()), token)).InstanceId!;
        var occupied = Turn();
        try
        {
            await blocker.Entered.Task.WaitAsync(token);
            if (held is null)
            {
                await FireAsync();
                Assert.Equal(1, await Turn());
            }
            else
            {
                Assert.Empty(await store.ClaimAsync(Claim(), token));
                using var stop = new CancellationTokenSource();
                var failures = new ConcurrentQueue<Exception>();
                var recovery = pump.RecoverExpiredAsync(1, tick, failures.Enqueue, stop.Token, token);
                try
                {
                    clock.Advance(tick);
                    // Wait for the recovered visit to give up its grant. There is no second
                    // scan and no real-time delay or timeout in the scheduling assertion.
                    while (failures.IsEmpty && !await authority.UpdateAuthorityAsync(id.Value,
                        (row, _) => row.Epoch > lost!.Epoch && row.Current is null, token))
                        await Task.Yield();
                }
                finally
                {
                    await stop.CancelAsync();
                    await recovery.WaitAsync(token);
                }
                Assert.Empty(failures);
                Assert.Equal(OutboxRecordState.Claimed, (await store.GetStateAsync(held.OutboxRecordId, token)).Value);
                Assert.True(await store.ReleaseAsync(held.OutboxRecordId, held.DispatchAttempt, token));
            }

            // No second poll, tick, or sibling completion may explain the second physical invocation.
            Assert.False(occupied.IsCompleted);
            var entries = lookup.Entries.ToArray();
            Assert.Equal([1, 2], entries.Select(e => e.Context.AttemptNumber));
            Assert.Single(entries.Select(e => e.Context.OperationId).Distinct());
            Assert.NotEqual(entries[0].Dispatch.Id, entries[1].Dispatch.Id);
            if (lost is not null) Assert.True(entries[1].Dispatch.Grant.Epoch > lost.Epoch);
            Assert.Equal(backoffMs == 0 ? clock.GetUtcNow() - FirstCall : startTime, entries[0].At);
            Assert.Equal(clock.GetUtcNow(), entries[1].At);
            foreach (var entry in entries)
            {
                Assert.Equal(id, entry.Context.WorkflowInstanceId);
                Assert.True(entry.Fiber.AttemptInFlight);
                Assert.Equal(entry.Context.OperationId.Value, entry.Fiber.LogicalOperationKey);
                Assert.Equal(entry.Context.AttemptNumber, entry.Fiber.RetryAttempt);
                Assert.Equal(entry.At + Timeout, entry.Fiber.TimeoutDeadline);
                Assert.Equal(entry.Fiber.TimeoutDeadline, entry.Dispatch.Deadline);
                Assert.Equal(entry.Fiber.LogicalOperationKey, entry.Dispatch.Operation);
                Assert.Equal(entry.Fiber.RetryAttempt, entry.Dispatch.Attempt);
            }
            var lookupPath = backoffMs == 0 ? "root/2" : "root/1";
            Assert.Single((await History()).OfType<WorkflowStepCompletedEvent>(), e => e.StepPath == lookupPath);
            // The dispatch segment may have spent its last command committing the step.
            await Turn();
            var history = await History();
            Assert.Empty(history.OfType<WorkflowContinuationAttemptFailedEvent>());
            Assert.Empty(history.OfType<WorkflowStepFailedEvent>());
            Assert.Single(history.OfType<WorkflowStepCompletedEvent>(), e => e.StepPath == lookupPath);
            Assert.Equal(WorkflowInstanceStatus.Completed, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
            var final = DurableExecutionEnvelopeV2.Deserialize((await store.LoadCheckpointAsync(id, token)).Value.Payload);
            Assert.Equal(DurableStartInput.Capture(42).Payload.Payload, final.Output!.Payload);
            Assert.Equal(2, lookup.Entries.Count);
        }
        finally
        {
            blocker.Release.TrySetResult();
            await occupied.WaitAsync(token);
        }
        Assert.Equal(1, blocker.Count);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await store.GetAsync(sibling, token)).Value.Status);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("AC", "AC-676")]
    public async Task StopDuringFinalTailRead_PreservesTheExactAdmissionForAFreshTurn(int stoppedAttempt)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        watchdog.CancelAfter(TimeSpan.FromSeconds(20));
        var token = watchdog.Token;
        var clock = new FakeTimeProvider();
        using var store = new DurableTestStore(clock);
        var authority = (IInstanceAuthorityStore)store.Events;
        var lookup = new Lookup(store, clock, failFirst: stoppedAttempt == 2);
        using var services = new ServiceCollection().AddSingleton(lookup).BuildServiceProvider();
        var gate = new EntryReadGate(store.Events, stoppedAttempt);
        var commands = new DurableCommandRuntime(gate) { AuthorityPort = authority };
        gate.PreparingEntry = commands.HasRunningStep;
        var processor = new DurableCommandProcessor(commands);
        var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(services), clock, projectionStore: store);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Then<Lookup>().WithRetry(2, TimeSpan.Zero).WithStepTimeout(Timeout).End().Build();
        runtime.RegisterDefinition(flow);
        var input = DurableStartInput.Capture(42);
        var id = (await new DurableStartService(new DurableCommandProcessor(store.Events)).StartOrGetAsync(
            new StartOrGetRequest("stop-before-entry", flow.DefinitionId, flow.DefinitionVersion,
                flow.DefinitionFingerprint.Value, input.Fingerprint.Value, input.Payload, clock.GetUtcNow()), token)).InstanceId!;
        var pump = new DurableContinuationPump(store, runtime, processor, clock, maxDegreeOfParallelism: 1);
        Task<int> Turn(CancellationToken stop) =>
            pump.PumpOnceAsync(new OutboxClaimRequest(8, clock.GetUtcNow(), Lease), token, stop);

        using var admission = new CancellationTokenSource();
        var visit = Turn(admission.Token);
        var version = await gate.Reached.Task.WaitAsync(token);
        var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
        await admission.CancelAsync();
        gate.Release.TrySetResult();
        await visit.WaitAsync(token);

        Assert.Equal(checkpoint.StreamVersion, version);
        var pending = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers);
        Assert.True(pending.AttemptInFlight);
        Assert.Equal(stoppedAttempt, pending.RetryAttempt);
        Assert.Equal(stoppedAttempt - 1, lookup.Entries.Count);
        Assert.Equal(version, (await store.LoadCheckpointAsync(id, token)).Value.StreamVersion);
        Assert.False(await authority.UpdateAuthorityAsync(id.Value, (row, _) =>
            row.Activity.Values.Any(a => a.Dispatch.Attempt == stoppedAttempt), token));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await Turn(token) > 0);
        Assert.Equal(Enumerable.Range(1, stoppedAttempt), lookup.Entries.Select(e => e.Context.AttemptNumber));
        var resumed = lookup.Entries.Last();
        Assert.Equal(pending.LogicalOperationKey, resumed.Dispatch.Operation);
        Assert.Equal(pending.TimeoutDeadline, resumed.Dispatch.Deadline);
        var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        Assert.Empty(history.OfType<WorkflowContinuationAttemptFailedEvent>());
        Assert.Single(history.OfType<WorkflowStepCompletedEvent>());
        Assert.Equal(WorkflowInstanceStatus.Completed, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
    }

    [Fact]
    [Trait("AC", "AC-677")]
    public async Task StopWhileRetryWaitsForCapacity_ReleasesTheVisitButKeepsThePhysicalSlot()
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        watchdog.CancelAfter(TimeSpan.FromSeconds(20));
        var token = watchdog.Token;
        var clock = new FakeTimeProvider();
        using var store = new DurableTestStore(clock);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = new Lookup(store, clock, holdFirst: release.Task);
        using var services = new ServiceCollection().AddSingleton(lookup).BuildServiceProvider();
        var registry = new DurableDefinitionRegistry(int.MaxValue, services, new Dictionary<Type, int> { [typeof(Lookup)] = 1 });
        var processor = new DurableCommandProcessor(store.Events);
        var runtime = new DurableWorkflowRuntime(processor, registry, clock);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Then<Lookup>().WithRetry(2, TimeSpan.Zero).WithStepTimeout(Timeout).End().Build();
        runtime.RegisterDefinition(flow);
        var input = DurableStartInput.Capture(42);
        var id = (await new DurableStartService(processor).StartOrGetAsync(
            new StartOrGetRequest("stop-waiter", flow.DefinitionId, flow.DefinitionVersion,
                flow.DefinitionFingerprint.Value, input.Fingerprint.Value, input.Payload, clock.GetUtcNow()), token)).InstanceId!;
        var pump = new DurableContinuationPump(store, runtime, processor, clock, maxDegreeOfParallelism: 1);
        using var admission = new CancellationTokenSource();
        var visit = pump.PumpOnceAsync(new OutboxClaimRequest(8, clock.GetUtcNow(), Lease), token, admission.Token);
        try
        {
            while (lookup.Entries.IsEmpty)
            {
                Assert.False(visit.IsCompleted);
                token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            // The timeout makes a retry eligible while the uncooperative body still owns its slot.
            clock.Advance(Timeout);
            while (Assert.Single(registry.StepThrottleSnapshots).WaitDepth == 0)
            {
                Assert.False(visit.IsCompleted);
                token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            await admission.CancelAsync();
            await visit.WaitAsync(token);
            var throttle = Assert.Single(registry.StepThrottleSnapshots);
            Assert.Equal(1, throttle.ActiveSlots);
            Assert.Equal(0, throttle.WaitDepth);
            var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
            var pending = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers);
            Assert.Equal(Assert.Single(lookup.Entries).Dispatch.Operation, pending.LogicalOperationKey);
            Assert.Equal(2, pending.RetryAttempt);
            Assert.False(pending.AttemptInFlight);
            Assert.Null(pending.TimeoutDeadline);
        }
        finally
        {
            release.TrySetResult();
            await processor.Runtime.DrainPhysicalAsync(token);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await pump.PumpOnceAsync(new OutboxClaimRequest(8, clock.GetUtcNow(), Lease), token) > 0);
        Assert.Equal([1, 2], lookup.Entries.Select(e => e.Context.AttemptNumber));
        Assert.Single(lookup.Entries.Select(e => e.Dispatch.Operation).Distinct());
        Assert.Equal(clock.GetUtcNow() + Timeout, lookup.Entries.Last().Dispatch.Deadline);
        Assert.Equal(0, Assert.Single(registry.StepThrottleSnapshots).ActiveSlots);
        var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        Assert.Empty(history.OfType<WorkflowContinuationAttemptFailedEvent>());
        Assert.Equal(WorkflowInstanceStatus.Completed, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
    }

    // Ignore aggregate reloads. Intercept only the read made inside the prepared step's
    // cancellation scope, before the provider has admitted a physical dispatch.
    private sealed class EntryReadGate(IWorkflowEventStore inner, int attempt) : IWorkflowEventStore
    {
        internal Func<InstanceId, bool>? PreparingEntry { get; set; }
        internal TaskCompletionSource<StreamVersion> Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<WorkflowEvent>> LoadTailAsync(WorkflowStreamId stream, StreamVersion after, CancellationToken token)
        {
            if (PreparingEntry?.Invoke(stream.InstanceId) == true)
            {
                var checkpoint = (await inner.LoadCheckpointAsync(stream.InstanceId, token)).Value;
                var fiber = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers.Single();
                if (fiber.AttemptInFlight && fiber.RetryAttempt == attempt && Reached.TrySetResult(after))
                    await Release.Task.WaitAsync(token);
            }
            return await inner.LoadTailAsync(stream, after, token);
        }

        public Task<Option<CheckpointWrite>> LoadCheckpointAsync(InstanceId id, CancellationToken token) => inner.LoadCheckpointAsync(id, token);
        public Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token) => inner.AppendAsync(batch, token);
        public Task<Option<DagRunCheckpointV1>> LoadDagRunCheckpointAsync(WorkflowStreamId id, CancellationToken token) => inner.LoadDagRunCheckpointAsync(id, token);
        public Task<Option<DagRunDiscoveryV1>> GetDagRunByStartKeyAsync(DagRunStartKeyV1 key, CancellationToken token) => inner.GetDagRunByStartKeyAsync(key, token);
        public Task<IReadOnlyList<DagRunRecordV1>> LoadDagRunTailAsync(WorkflowStreamId id, StreamVersion after, CancellationToken token) => inner.LoadDagRunTailAsync(id, after, token);
        public Task<DagRunLeaseResultV1> AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token) => inner.AcquireDagRunLeaseAsync(request, token);
        public Task<DagRunLeaseResultV1> RenewDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token) => inner.RenewDagRunLeaseAsync(request, token);
        public Task<DagRunLeaseResultV1> ReleaseDagRunLeaseAsync(DagRunFenceV1 fence, CancellationToken token) => inner.ReleaseDagRunLeaseAsync(fence, token);
        public Task CancelDagRunLeaseRequestAsync(Guid run, Guid owner, Guid request, CancellationToken token) => inner.CancelDagRunLeaseRequestAsync(run, owner, request, token);
        public Task<IReadOnlyList<DagRunDiscoveryV1>> ListRecoverableDagRunsAsync(DagRunDiscoveryRequestV1 request, CancellationToken token) => inner.ListRecoverableDagRunsAsync(request, token);
        public Task<DagRunSubscribeResultV1> SubscribeDagRunAsync(DagRunSubscriptionV1 subscription, CancellationToken token) => inner.SubscribeDagRunAsync(subscription, token);
        public Task UnsubscribeDagRunAsync(Guid subscription, Guid recipient, CancellationToken token) => inner.UnsubscribeDagRunAsync(subscription, recipient, token);
        public Task<int> PruneExpiredDagRunObserversAsync(int max, CancellationToken token) => inner.PruneExpiredDagRunObserversAsync(max, token);
    }

    private sealed class Blocker : IStep<int>
    {
        internal int Count;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Count);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new StepResult.Completed();
        }
    }

    private sealed record Entry(StepExecutionContext Context, DateTimeOffset At, DurableFiberState Fiber, PhysicalDispatch Dispatch);

    private sealed class Lookup(DurableTestStore store, FakeTimeProvider clock, bool failFirst = true, Task? holdFirst = null) : IStep<int>
    {
        internal ConcurrentQueue<Entry> Entries { get; } = new();

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var id = context.Execution.WorkflowInstanceId;
            var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
            var fiber = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers.Single();
            var dispatch = await ((IInstanceAuthorityStore)store.Events).UpdateAuthorityAsync(id.Value, (row, _) =>
                row.Activity.Values.Single(a => a.Returned is null && !a.Residual).Dispatch, token);
            Entries.Enqueue(new Entry(context.Execution, clock.GetUtcNow(), fiber, dispatch));
            if (holdFirst is not null && context.Execution.AttemptNumber == 1)
                await holdFirst;
            else if (failFirst && context.Execution.AttemptNumber == 1)
            {
                clock.Advance(FirstCall);
                throw new TimeoutException("Synthetic lookup failure");
            }
            return new StepResult.Completed();
        }
    }
}
