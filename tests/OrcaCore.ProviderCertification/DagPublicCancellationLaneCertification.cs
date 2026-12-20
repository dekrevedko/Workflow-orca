using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.Tests;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task CancelsParkedDagFromAnotherHostAndRetiresLiveLaneAsync(Func<IServiceCollection> provider, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        token = timeout.Token;
        var releaseEvent = WorkflowEventContract.Create(EventName.Create("lane-cancellation-release"), EventContractVersion.Initial);
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Wait(releaseEvent, state => CorrelationId.Create($"lane-{state.Value}"))
            .End(state => state.Value).Build();
        var oldEntered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthyEntered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateMarkerEntered = NewSignal();
        using var releaseOld = new ManualResetEventSlim();
        using var releaseHealthy = new ManualResetEventSlim();
        using var releaseCancelRead = new ManualResetEventSlim();
        using var finishLateRead = new ManualResetEventSlim();
        var oldMaps = 0;
        var healthyMaps = 0;
        var inMapper = new AsyncLocal<bool>();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create("parked"), child.Reference).MapInput(_ => 10);
        graph.Node(DagNodeId.Create("blocked"), child.Reference).MapInput(_ =>
        {
            Interlocked.Increment(ref oldMaps);
            inMapper.Value = true;
            oldEntered.TrySetResult(Thread.CurrentThread);
            releaseOld.Wait(token);
            return 11;
        });
        var plan = graph.Build();
        var healthyGraph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        healthyGraph.Node(DagNodeId.Create("healthy"), child.Reference).MapInput(_ =>
        {
            if (Interlocked.Increment(ref healthyMaps) == 1) healthyEntered.TrySetResult(Thread.CurrentThread);
            else lateMarkerEntered.TrySetResult();
            releaseHealthy.Wait(token);
            return 42;
        });
        var healthyPlan = healthyGraph.Build();
        Guid target = default;
        Guid healthyId = default;
        long cancelVersion = 0;
        long terminalVersion = 0;
        var observeLate = 0;
        var cancelRead = NewSignal();
        var suppressCancelDiscovery = NewSignal();
        var lateRead = NewSignal();
        var oldTerminal = NewSignal();
        var healthyTerminal = NewSignal();
        var parked = new TaskCompletionSource<WorkflowWaitRegisteredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthyWait = new TaskCompletionSource<WorkflowWaitRegisteredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var schedulerProbe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records.FirstOrDefault(record => record.Kind == DagRunRecordKindV1.Created) is { } created && target == Guid.Empty)
                    target = created.RunId;
            },
            RewriteCheckpoint = checkpoint =>
            {
                if (checkpoint.RunId != target || inMapper.Value) return checkpoint;
                var cancel = Volatile.Read(ref cancelVersion);
                if (cancel > 0 && checkpoint.StreamVersion.Value >= cancel && cancelRead.TrySetResult())
                    releaseCancelRead.Wait(token);
                var terminal = Volatile.Read(ref terminalVersion);
                if (Volatile.Read(ref observeLate) != 0 && terminal > 0 && checkpoint.StreamVersion.Value >= terminal && lateRead.TrySetResult())
                    finishLateRead.Wait(token);
                return checkpoint;
            }
        };
        var cancelProbe = new DagEventStoreProbe
        {
            BeforeDiscovery = ct => suppressCancelDiscovery.Task.WaitAsync(ct),
            AfterAppend = batch =>
            {
                var cancellation = batch.DagRun?.Records.FirstOrDefault(record => record.RunId == target &&
                    record.Kind == DagRunRecordKindV1.CancellationRequested);
                if (cancellation != null) Volatile.Write(ref cancelVersion, cancellation.StreamVersion.Value);
            }
        };
        var workerProbe = new LimitProbe
        {
            AfterAppend = batch =>
            {
                foreach (var wait in batch.Events.OfType<WorkflowWaitRegisteredEvent>())
                {
                    if (wait.CorrelationId.Value == "lane-10") parked.TrySetResult(wait);
                    if (wait.CorrelationId.Value == "lane-42") healthyWait.TrySetResult(wait);
                }
                foreach (var record in batch.DagRun?.Records ?? [])
                {
                    if (record.Kind != DagRunRecordKindV1.Terminal) continue;
                    if (record.RunId == target && record.State == DagRunStateV1.Cancelled)
                    {
                        Volatile.Write(ref terminalVersion, record.StreamVersion.Value);
                        oldTerminal.TrySetResult();
                    }
                    if (record.RunId == healthyId && record.State == DagRunStateV1.Succeeded) healthyTerminal.TrySetResult();
                }
            }
        };
        var captureMeter = 0;
        Meter? owner = null;
        var active = -1;
        var retired = -1;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (Volatile.Read(ref captureMeter) == 0 || instrument.Meter.Name != "OrcaCore.Dag.Hosting" ||
                    instrument.Name is not ("orca.dag.evaluation.lanes.active" or "orca.dag.evaluation.lanes.retired")) return;
                owner ??= instrument.Meter;
                if (ReferenceEquals(owner, instrument.Meter)) current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) =>
        {
            if (!ReferenceEquals(instrument.Meter, owner)) return;
            if (instrument.Name == "orca.dag.evaluation.lanes.active") Volatile.Write(ref active, value);
            if (instrument.Name == "orca.dag.evaluation.lanes.retired") Volatile.Write(ref retired, value);
        });
        listener.Start();
        void AssertLanes(int expectedActive, int expectedRetired)
        {
            Volatile.Write(ref active, -1);
            Volatile.Write(ref retired, -1);
            listener.RecordObservableInstruments();
            Assert.Equal((expectedActive, expectedRetired), (Volatile.Read(ref active), Volatile.Read(ref retired)));
        }
        IServiceCollection SchedulerProvider() => provider().AddSingleton<IWorkflowOutboxStore>(new FakeWorkflowEventStore());
        using var scheduler = FacadeHost(SchedulerProvider(), schedulerProbe, child, dagLimit: 2);
        var workerServices = provider();
        workerServices.AddOrcaCoreEventReader(releaseEvent);
        var port = workerServices.Last(descriptor => descriptor.ServiceType == typeof(IWorkflowOutboxStore));
        workerServices.AddSingleton(sp => new CancellationJoinHold((IWorkflowOutboxStore)port.ImplementationFactory!(sp), () => target));
        workerServices.AddSingleton<IWorkflowOutboxStore>(sp => sp.GetRequiredService<CancellationJoinHold>());
        using var worker = FacadeHost(workerServices, workerProbe, child, dagLimit: null);
        workerProbe.Inbox = worker.Services.GetRequiredService<IWorkflowInboxStore>();
        var outbox = worker.Services.GetRequiredService<CancellationJoinHold>();
        var definition = scheduler.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var cancelStarted = false;
        using var canceller = FacadeHost(SchedulerProvider(), cancelProbe, child, dagLimit: 1);
        var cancelDefinition = canceller.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        try
        {
            await worker.StartAsync(token);
            Volatile.Write(ref captureMeter, 1);
            await scheduler.StartAsync(token);
            Volatile.Write(ref captureMeter, 0);
            Assert.NotNull(owner);
            var run = (await definition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("cancel-lane-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            var rootWait = await parked.Task.WaitAsync(token);
            var oldThread = await oldEntered.Task.WaitAsync(token);
            var rootProjection = (await worker.Services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(rootWait.InstanceId, token)).Value;
            Assert.Equal(WorkflowInstanceStatus.Waiting, rootProjection.Status);
            Assert.Equal(rootWait.WaitId, Assert.Single(rootProjection.ActiveWaits).WaitId);
            AssertLanes(1, 0);
            await canceller.StartAsync(token);
            cancelStarted = true;
            var remote = await cancelDefinition.GetRunAsync(run.RunId, token);
            Assert.Equal(DagCancellationRequestStatus.Requested, await remote.RequestCancellationAsync(token));
            Assert.True(Volatile.Read(ref cancelVersion) > 0);
            var heldCancel = await outbox.HeldCancel.Task.WaitAsync(token);
            Assert.Equal(target, heldCancel.DagRunOwner);
            Assert.Equal(OutboxRecordState.Claimed, (await outbox.GetStateAsync(heldCancel.OutboxRecordId, token)).Value);
            var operations = worker.Services.GetRequiredService<IWorkflowOperationalStore>();
            var cancelPressure = (await operations.GetOperatorStatisticsAsync(token)).Pressure;
            Assert.Equal(1, cancelPressure.InternalDagClaimedCount);
            Assert.Equal(0, cancelPressure.DagObserverClaimedCount);
            Assert.Equal(0, cancelPressure.ExternalOutboxClaimedCount);
            outbox.ReleaseCancel.TrySetResult();
            var heldJoin = await outbox.HeldJoin.Task.WaitAsync(token);
            Assert.Equal(target, heldJoin.DagRunOwner);
            Assert.Equal(OutboxRecordState.Claimed, (await outbox.GetStateAsync(heldJoin.OutboxRecordId, token)).Value);
            Assert.Equal(OutboxRecordState.Dispatched, (await outbox.GetStateAsync(heldCancel.OutboxRecordId, token)).Value);
            var joinPressure = (await operations.GetOperatorStatisticsAsync(token)).Pressure;
            Assert.Equal(1, joinPressure.InternalDagClaimedCount);
            Assert.Equal(0, joinPressure.DagObserverClaimedCount);
            Assert.Equal(0, joinPressure.ExternalOutboxClaimedCount);
            outbox.ReleaseExternal.TrySetResult();
            var childProjection = (await worker.Services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(rootWait.InstanceId, token)).Value;
            Assert.Equal(WorkflowInstanceStatus.Cancelled, childProjection.Status);
            var cancellation = await FacadeReadAsync(workerProbe.Inner, target, token);
            Assert.Equal(DagRunStateV1.CancellationRequested, cancellation.State);
            Assert.Equal(DagNodeStateV1.CancellationRequested, cancellation.Nodes[0].State);
            Assert.Equal(rootWait.InstanceId, cancellation.Nodes[0].ChildInstanceId);
            Assert.Equal(DagNodeStateV1.Cancelled, cancellation.Nodes[1].State);
            Assert.Null(cancellation.Nodes[1].Input);
            Assert.Null(cancellation.Nodes[1].ChildInstanceId);
            Assert.Equal(1, Volatile.Read(ref oldMaps));
            Assert.True(oldThread.IsAlive);
            await cancelRead.Task.WaitAsync(token);
            var healthyDefinition = scheduler.Services.GetRequiredService<IDagDefinitionRegistry>().Register(healthyPlan).GetHandleOrThrow();
            var healthy = (await healthyDefinition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("healthy-lane-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            healthyId = healthy.RunId.Value;
            releaseCancelRead.Set();
            var healthyThread = await healthyEntered.Task.WaitAsync(token);
            Assert.True(oldThread.IsAlive);
            AssertLanes(1, 1);
            outbox.ReleaseJoin.TrySetResult();
            await oldTerminal.Task.WaitAsync(token);
            await outbox.JoinDispatched.Task.WaitAsync(token);
            Assert.Equal(OutboxRecordState.Dispatched, (await outbox.GetStateAsync(heldJoin.OutboxRecordId, token)).Value);
            Assert.True(oldThread.IsAlive);
            var oldStream = WorkflowStreamId.ForDagRun(target);
            var terminalTail = await workerProbe.Inner.LoadDagRunTailAsync(oldStream, StreamVersion.Empty, token);
            var terminalState = await FacadeReadAsync(workerProbe.Inner, target, token);
            Assert.Equal(DagRunStateV1.Cancelled, terminalState.State);
            Assert.Equal(DagNodeStateV1.Cancelled, terminalState.Nodes[0].State);
            Assert.Equal(rootWait.InstanceId, terminalState.Nodes[0].ChildInstanceId);
            Assert.Null(terminalState.Nodes[1].Input);
            Assert.Null(terminalState.Nodes[1].ChildInstanceId);
            releaseHealthy.Set();
            var healthyChild = await healthyWait.Task.WaitAsync(token);
            var inbound = WorkflowInboundEvent.Create(releaseEvent, EventId.Create("lane-healthy-" + Guid.NewGuid().ToString("N")),
                healthyChild.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(healthyChild.InstanceId));
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await worker.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token));
            await healthyTerminal.Task.WaitAsync(token);
            Assert.Equal(DagRunStatus.Succeeded, (await healthy.WaitForTerminalAsync(token)).Status);
            Assert.True(healthyThread.Join(TimeSpan.FromSeconds(20)), "the healthy dedicated worker exits after terminal retirement");
            Assert.True(oldThread.IsAlive);
            Volatile.Write(ref observeLate, 1);
            releaseOld.Set();
            Assert.True(oldThread.Join(TimeSpan.FromSeconds(20)), "the retired mapper thread exits after release");
            await lateRead.Task.WaitAsync(token);
            AssertLanes(0, 0);
            finishLateRead.Set();
            // The old worker's completion wake is enqueued before it exits. A later
            // marker mapping fences the single dispatcher after that wake/read.
            _ = (await healthyDefinition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("late-lane-marker-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            await lateMarkerEntered.Task.WaitAsync(token);
            var after = await workerProbe.Inner.LoadDagRunTailAsync(oldStream, StreamVersion.Empty, token);
            Assert.Equal(JsonSerializer.Serialize(terminalTail, Json), JsonSerializer.Serialize(after, Json));
            Assert.Equal(1, Volatile.Read(ref oldMaps));
            Assert.Equal(2, Volatile.Read(ref healthyMaps));
            Assert.Single(after, record => record.Kind == DagRunRecordKindV1.InputAdmitted);
            Assert.DoesNotContain(after, record => record.Kind == DagRunRecordKindV1.InputAdmitted &&
                record.ChangedNodes.Any(node => node.Ordinal == 1));
            Assert.Single(after, record => record.Kind == DagRunRecordKindV1.ChildJoined && record.ChangedNodes.Any(node => node.Ordinal == 0));
        }
        finally
        {
            Volatile.Write(ref captureMeter, 0);
            releaseCancelRead.Set();
            finishLateRead.Set();
            releaseOld.Set();
            releaseHealthy.Set();
            outbox.ReleaseCancel.TrySetResult();
            outbox.ReleaseJoin.TrySetResult();
            outbox.ReleaseExternal.TrySetResult();
            if (cancelStarted) await StopFacadeHost(canceller);
            await StopFacadeHost(scheduler);
            await StopFacadeHost(worker);
        }
    }

    private sealed class CancellationJoinHold(IWorkflowOutboxStore inner, Func<Guid> target) : IWorkflowOutboxStore
    {
        private int heldCancel;
        private int held;
        internal TaskCompletionSource<OutboxWrite> HeldCancel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCancel { get; } = NewSignal();
        internal TaskCompletionSource JoinDispatched { get; } = NewSignal();
        internal TaskCompletionSource<OutboxWrite> HeldJoin { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseJoin { get; } = NewSignal();
        internal TaskCompletionSource ReleaseExternal { get; } = NewSignal();
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken token) =>
            throw new InvalidOperationException("The shipped pumps must claim through their lane.");
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            // Lifecycle publications share the external lane. Keep that independent
            // pump before its native claim while sampling the held DAG claims.
            if (request.KindSelector?.Matches("workflow-lifecycle-v1") != false)
                await ReleaseExternal.Task.WaitAsync(token);
            var claimed = await inner.ClaimAsync(request, token);
            var cancel = claimed.FirstOrDefault(write => write.Kind == "dag-child-cancel-v1" && write.DagRunOwner == target());
            if (cancel != null && Interlocked.CompareExchange(ref heldCancel, 1, 0) == 0)
            {
                HeldCancel.TrySetResult(cancel);
                await ReleaseCancel.Task.WaitAsync(token);
            }
            var join = claimed.FirstOrDefault(write => write.Kind == "dag-child-join-v1" && write.DagRunOwner == target());
            if (join != null && Interlocked.CompareExchange(ref held, 1, 0) == 0)
            {
                HeldJoin.TrySetResult(join);
                await ReleaseJoin.Task.WaitAsync(token);
            }
            return claimed;
        }
        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            var result = await inner.MarkAsync(id, attempt, state, token);
            if (result && state == OutboxRecordState.Dispatched && HeldJoin.Task.IsCompletedSuccessfully &&
                id == HeldJoin.Task.Result.OutboxRecordId) JoinDispatched.TrySetResult();
            return result;
        }
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) => inner.GetDispatchSnapshotAsync(id, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) => inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => inner.ReleaseAsync(id, attempt, token);
    }
}
