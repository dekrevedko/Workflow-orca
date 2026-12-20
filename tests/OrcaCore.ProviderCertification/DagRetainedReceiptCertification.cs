using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.Tests;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task RetainsReceiptAcrossVersionConflictAsync(Func<IServiceCollection> provider,
        Func<DateTimeOffset> now, Action<TimeSpan> advance, Action<IServiceProvider>? configureStore, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        token = timeout.Token;
        var releaseEvent = WorkflowEventContract.Create(EventName.Create("retained-receipt-release"), EventContractVersion.Initial);
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Wait(releaseEvent, state => CorrelationId.Create($"retained-{state.Value}"))
            .End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create("root"), child.Reference).MapInput(_ => 10);
        var mapperEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseMapper = new ManualResetEventSlim();
        var maps = 0;
        var higher = graph.Node(DagNodeId.Create("higher"), child.Reference).MapInput(_ =>
        {
            Interlocked.Increment(ref maps);
            mapperEntered.TrySetResult();
            releaseMapper.Wait(token);
            return 11;
        });
        var plan = graph.Build();
        var rootWait = new TaskCompletionSource<WorkflowWaitRegisteredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var higherWait = new TaskCompletionSource<WorkflowWaitRegisteredEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootJoined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldFenceReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootJoinReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootAdmissionReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid target = default;
        RetainedAcquireProbe? schedulerProbe = null;
        schedulerProbe = new RetainedAcquireProbe
        {
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records.FirstOrDefault(record => record.Kind == DagRunRecordKindV1.Created) is { } created)
                    target = created.RunId;
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.InputAdmitted &&
                    record.ChangedNodes.Any(node => node.Ordinal == 0)) == true) rootAdmitted.TrySetResult();
            },
            AfterLeaseRelease = fence =>
            {
                if (fence.RunId == target && rootAdmitted.Task.IsCompleted) rootAdmissionReleased.TrySetResult();
                if (schedulerProbe is { } probe && probe.Grant.Task.IsCompletedSuccessfully && fence == probe.Grant.Task.Result.Fence)
                    oldFenceReleased.TrySetResult();
            }
        };
        var workerProbe = new LimitProbe
        {
            AfterAppend = batch =>
            {
                foreach (var wait in batch.Events.OfType<WorkflowWaitRegisteredEvent>())
                {
                    if (wait.CorrelationId.Value == "retained-10") rootWait.TrySetResult(wait);
                    if (wait.CorrelationId.Value == "retained-11") higherWait.TrySetResult(wait);
                }
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.ChildJoined &&
                    record.ChangedNodes.Any(node => node.Ordinal == 0 && node.State == DagNodeStateV1.Succeeded)) == true)
                    rootJoined.TrySetResult();
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.Terminal &&
                    record.State == DagRunStateV1.Succeeded) == true)
                    terminalCommitted.TrySetResult();
            },
            AfterLeaseRelease = fence =>
            {
                if (fence.RunId == target && rootJoined.Task.IsCompleted) rootJoinReleased.TrySetResult();
            }
        };
        var schedulerServices = provider().AddSingleton<IWorkflowOutboxStore>(new FakeWorkflowEventStore());
        using var scheduler = FacadeHost(schedulerServices, schedulerProbe, child, dagLimit: 2);
        using var worker = FacadeHost(provider().AddOrcaCoreEventReader(releaseEvent), workerProbe, child, dagLimit: null);
        workerProbe.Inbox = worker.Services.GetRequiredService<IWorkflowInboxStore>();
        configureStore?.Invoke(scheduler.Services);
        configureStore?.Invoke(worker.Services);
        var schedulerDefinition = scheduler.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        await worker.StartAsync(token);
        await scheduler.StartAsync(token);
        try
        {
            var run = (await schedulerDefinition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("retained-conflict-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            var root = await rootWait.Task.WaitAsync(token);
            await rootAdmissionReleased.Task.WaitAsync(token);
            await mapperEntered.Task.WaitAsync(token);
            var initial = await FacadeReadAsync(workerProbe.Inner, target, token);
            Assert.Equal(DagNodeStateV1.StartAuthorized, initial.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.Ready, initial.Nodes[1].State);
            schedulerProbe.Arm(target);
            releaseMapper.Set();
            var held = await schedulerProbe.Grant.Task.WaitAsync(token);
            Assert.Equal(DagRunLeaseOutcomeV1.Granted, held.Outcome);
            Assert.NotNull(held.Fence);
            var oldVersion = Assert.IsType<StreamVersion>(held.CurrentVersion);
            var hardDeadline = Assert.IsType<DateTimeOffset>(held.HardDeadline);
            var delta = hardDeadline - now() + TimeSpan.FromSeconds(1);
            advance(delta > TimeSpan.Zero ? delta : TimeSpan.FromSeconds(16));
            Assert.True(now() > hardDeadline);
            async Task ResumeAsync(WorkflowWaitRegisteredEvent wait)
            {
                var inbound = WorkflowInboundEvent.Create(releaseEvent, EventId.Create("retained-" + wait.InstanceId.Value.ToString("D")),
                    wait.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(wait.InstanceId));
                Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await worker.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token));
            }
            await ResumeAsync(root);
            await rootJoined.Task.WaitAsync(token);
            await rootJoinReleased.Task.WaitAsync(token);
            var afterJoin = await FacadeReadAsync(workerProbe.Inner, target, token);
            Assert.True(afterJoin.StreamVersion.Value > oldVersion.Value);
            Assert.Equal(DagNodeStateV1.Succeeded, afterJoin.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.Ready, afterJoin.Nodes[1].State);
            Assert.Null(afterJoin.Nodes[1].Input);
            Assert.Null(afterJoin.Nodes[1].ChildInstanceId);
            var stream = WorkflowStreamId.ForDagRun(target);
            var afterJoinTail = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Single(afterJoinTail, record => record.Kind == DagRunRecordKindV1.InputAdmitted);
            Assert.Equal(1, Volatile.Read(ref maps));

            schedulerProbe.ReleaseGrant.TrySetResult();
            await schedulerProbe.RetryEntered.Task.WaitAsync(token);
            await oldFenceReleased.Task.WaitAsync(token);
            var conflictRead = await schedulerProbe.NewerRead.Task.WaitAsync(token);
            Assert.True(conflictRead.Value > oldVersion.Value);
            var whileRetryHeld = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Equal(afterJoinTail.Select(record => (record.StreamVersion, record.Kind)),
                whileRetryHeld.Select(record => (record.StreamVersion, record.Kind)));
            Assert.Equal(1, Volatile.Read(ref maps));
            schedulerProbe.ReleaseRetry.TrySetResult();
            var second = await higherWait.Task.WaitAsync(token);
            await ResumeAsync(second);
            await terminalCommitted.Task.WaitAsync(token);
            Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(token)).Status);
            Assert.Equal(new DagNodeOutputResult<int>.Available(11), await run.GetOutputAsync(higher, token));
            Assert.Equal(1, Volatile.Read(ref maps));
            var tail = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            var admissions = tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes)).ToArray();
            Assert.Equal(new[] { 0, 1 }, admissions.Select(node => node.Ordinal));
            Assert.Equal("11"u8.ToArray(), admissions[1].InputWrite!.Bytes);
            var starts = await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(second.InstanceId), StreamVersion.Empty, token);
            var started = Assert.Single(starts.OfType<WorkflowStartedEvent>());
            Assert.Equal("11"u8.ToArray(), started.InputPayload);
            Assert.Equal(admissions[1].ChildInstanceId, second.InstanceId);
        }
        finally
        {
            releaseMapper.Set();
            schedulerProbe.ReleaseGrant.TrySetResult();
            schedulerProbe.ReleaseRetry.TrySetResult();
            await StopFacadeHost(scheduler);
            await StopFacadeHost(worker);
        }
    }

    private sealed class RetainedAcquireProbe : DagEventStoreProbe, IWorkflowEventStore
    {
        private Guid target;
        private int phase;
        private long oldVersion;
        internal TaskCompletionSource<DagRunLeaseResultV1> Grant { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseGrant { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RetryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseRetry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<StreamVersion> NewerRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm(Guid run) { target = run; Volatile.Write(ref phase, 1); }
        async Task<DagRunLeaseResultV1> IWorkflowEventStore.AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token)
        {
            if (request.RunId == target && request.Purpose == DagRunLeasePurposeV1.Admission &&
                Interlocked.CompareExchange(ref phase, 3, 2) == 2)
            {
                RetryEntered.TrySetResult();
                await ReleaseRetry.Task.WaitAsync(token);
            }
            var result = await Inner.AcquireDagRunLeaseAsync(request, token);
            if (request.RunId == target && request.Purpose == DagRunLeasePurposeV1.Admission &&
                result.Outcome == DagRunLeaseOutcomeV1.Granted && Interlocked.CompareExchange(ref phase, 2, 1) == 1)
            {
                Volatile.Write(ref oldVersion, result.CurrentVersion!.Value.Value);
                Grant.TrySetResult(result);
                await ReleaseGrant.Task.WaitAsync(token);
            }
            return result;
        }
        async Task<OrcaCore.Abstractions.Primitives.Option<DagRunCheckpointV1>> IWorkflowEventStore.LoadDagRunCheckpointAsync(WorkflowStreamId id, CancellationToken token)
        {
            var result = await Inner.LoadDagRunCheckpointAsync(id, token);
            if (id.DagRunId == target && ReleaseGrant.Task.IsCompleted && Volatile.Read(ref phase) >= 2 && result.HasValue &&
                result.Value.StreamVersion.Value > Volatile.Read(ref oldVersion)) NewerRead.TrySetResult(result.Value.StreamVersion);
            return result;
        }
    }
}
