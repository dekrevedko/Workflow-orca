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
    public static async Task RetainsReceiptAcrossCapacityDeferralAsync(Func<IServiceCollection> provider, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        token = timeout.Token;
        var releaseEvent = WorkflowEventContract.Create(EventName.Create("capacity-retry-release"), EventContractVersion.Initial);
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Wait(releaseEvent, state => CorrelationId.Create($"capacity-{state.Value}"))
            .End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var root = graph.Node(DagNodeId.Create("root"), child.Reference).MapInput(_ => 10);
        graph.Node(DagNodeId.Create("lower-one"), child.Reference).DependsOn(root).MapInput(_ => 11);
        graph.Node(DagNodeId.Create("lower-two"), child.Reference).DependsOn(root).MapInput(_ => 12);
        var highEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseHigh = new ManualResetEventSlim();
        var highMaps = 0;
        var high = graph.Node(DagNodeId.Create("high"), child.Reference).MapInput(_ =>
        {
            Interlocked.Increment(ref highMaps);
            highEntered.TrySetResult();
            releaseHigh.Wait(token);
            return 13;
        });
        var plan = graph.Build();
        var waits = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource<WorkflowWaitRegisteredEvent>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var rootJoined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootTurnReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferredTurnReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid target = default;
        CapacityAcquireProbe? aProbe = null;
        aProbe = new CapacityAcquireProbe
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
                if (fence.RunId == target && rootAdmitted.Task.IsCompleted) rootTurnReleased.TrySetResult();
                if (aProbe is { } probe && probe.Grant.Task.IsCompletedSuccessfully && fence == probe.Grant.Task.Result.Fence)
                    deferredTurnReleased.TrySetResult();
            }
        };
        var workerProbe = new LimitProbe
        {
            AfterAppend = batch =>
            {
                foreach (var wait in batch.Events.OfType<WorkflowWaitRegisteredEvent>())
                    for (var i = 0; i < waits.Length; i++)
                        if (wait.CorrelationId.Value == $"capacity-{10 + i}") waits[i].TrySetResult(wait);
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.ChildJoined &&
                    record.ChangedNodes.Any(node => node.Ordinal == 0 && node.State == DagNodeStateV1.Succeeded)) == true)
                    rootJoined.TrySetResult();
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.Terminal &&
                    record.State == DagRunStateV1.Succeeded) == true) terminalCommitted.TrySetResult();
            }
        };
        IServiceCollection SchedulerProvider() => provider().AddSingleton<IWorkflowOutboxStore>(new FakeWorkflowEventStore());
        using var a = FacadeHost(SchedulerProvider(), aProbe, child, dagLimit: 2);
        using var b = FacadeHost(SchedulerProvider(), child: child, dagLimit: 2);
        using var worker = FacadeHost(provider().AddOrcaCoreEventReader(releaseEvent), workerProbe, child, dagLimit: null);
        workerProbe.Inbox = worker.Services.GetRequiredService<IWorkflowInboxStore>();
        var aDefinition = a.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        _ = b.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        await worker.StartAsync(token);
        await a.StartAsync(token);
        var bStarted = false;
        try
        {
            var run = (await aDefinition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("capacity-retry-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            var rootWait = await waits[0].Task.WaitAsync(token);
            await rootTurnReleased.Task.WaitAsync(token);
            await highEntered.Task.WaitAsync(token);
            var initial = await FacadeReadAsync(workerProbe.Inner, target, token);
            Assert.Equal(new[] { DagNodeStateV1.StartAuthorized, DagNodeStateV1.Pending, DagNodeStateV1.Pending, DagNodeStateV1.Ready },
                initial.Nodes.Select(node => node.State));
            aProbe.Arm(target);
            releaseHigh.Set();
            await aProbe.BeforeAcquire.Task.WaitAsync(token);
            Assert.Equal(1, Volatile.Read(ref highMaps));
            async Task ResumeAsync(WorkflowWaitRegisteredEvent wait)
            {
                var inbound = WorkflowInboundEvent.Create(releaseEvent, EventId.Create("capacity-" + wait.InstanceId.Value.ToString("D")),
                    wait.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(wait.InstanceId));
                Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await worker.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token));
            }
            await ResumeAsync(rootWait);
            await rootJoined.Task.WaitAsync(token);
            await b.StartAsync(token);
            bStarted = true;
            var lowerOne = await waits[1].Task.WaitAsync(token);
            var lowerTwo = await waits[2].Task.WaitAsync(token);
            var projections = worker.Services.GetRequiredService<IWorkflowProjectionStore>();
            foreach (var wait in new[] { lowerOne, lowerTwo })
            {
                var projection = (await projections.GetAsync(wait.InstanceId, token)).Value;
                Assert.Equal(WorkflowInstanceStatus.Waiting, projection.Status);
                Assert.Equal(wait.WaitId, Assert.Single(projection.ActiveWaits).WaitId);
            }
            await StopFacadeHost(b);
            bStarted = false;
            var full = await FacadeReadAsync(workerProbe.Inner, target, token);
            Assert.Equal(new[] { DagNodeStateV1.Succeeded, DagNodeStateV1.StartAuthorized, DagNodeStateV1.StartAuthorized, DagNodeStateV1.Ready },
                full.Nodes.Select(node => node.State));
            Assert.Null(full.Nodes[3].Input);
            Assert.Null(full.Nodes[3].ChildInstanceId);
            Assert.Equal(1, Volatile.Read(ref highMaps));
            var stream = WorkflowStreamId.ForDagRun(target);
            var fullTail = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Equal(new[] { 0, 1, 2 }, fullTail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes).Ordinal));
            aProbe.ReleaseAcquire.TrySetResult();
            var grant = await aProbe.Grant.Task.WaitAsync(token);
            Assert.Equal(DagRunLeaseOutcomeV1.Granted, grant.Outcome);
            Assert.Equal(full.StreamVersion, grant.CurrentVersion);
            await deferredTurnReleased.Task.WaitAsync(token);
            var afterDeferred = await FacadeReadAsync(workerProbe.Inner, target, token);
            Assert.Equal(full.StreamVersion, afterDeferred.StreamVersion);
            Assert.Equal(DagNodeStateV1.Ready, afterDeferred.Nodes[3].State);
            Assert.Null(afterDeferred.Nodes[3].Input);
            Assert.Null(afterDeferred.Nodes[3].ChildInstanceId);
            var deferredTail = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Equal(fullTail.Select(record => (record.StreamVersion, record.Kind)),
                deferredTail.Select(record => (record.StreamVersion, record.Kind)));
            Assert.Equal(1, Volatile.Read(ref highMaps));

            await ResumeAsync(lowerOne);
            var highWait = await waits[3].Task.WaitAsync(token);
            Assert.Equal(1, Volatile.Read(ref highMaps));
            await ResumeAsync(lowerTwo);
            await ResumeAsync(highWait);
            await terminalCommitted.Task.WaitAsync(token);
            Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(token)).Status);
            Assert.Equal(new DagNodeOutputResult<int>.Available(13), await run.GetOutputAsync(high, token));
            Assert.Equal(1, Volatile.Read(ref highMaps));
            var finalTail = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            var admissions = finalTail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes)).ToArray();
            Assert.Equal(new[] { 0, 1, 2, 3 }, admissions.Select(node => node.Ordinal));
            Assert.Equal("13"u8.ToArray(), admissions[3].InputWrite!.Bytes);
            Assert.Equal(highWait.InstanceId, admissions[3].ChildInstanceId);
            var childTail = await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(highWait.InstanceId), StreamVersion.Empty, token);
            var started = Assert.Single(childTail.OfType<WorkflowStartedEvent>());
            Assert.Equal("13"u8.ToArray(), started.InputPayload);
        }
        finally
        {
            releaseHigh.Set();
            aProbe.ReleaseAcquire.TrySetResult();
            if (bStarted) await StopFacadeHost(b);
            await StopFacadeHost(a);
            await StopFacadeHost(worker);
        }
    }

    private sealed class CapacityAcquireProbe : DagEventStoreProbe, IWorkflowEventStore
    {
        private Guid target;
        private int armed;
        internal TaskCompletionSource BeforeAcquire { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseAcquire { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<DagRunLeaseResultV1> Grant { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Arm(Guid run) { target = run; Volatile.Write(ref armed, 1); }
        async Task<DagRunLeaseResultV1> IWorkflowEventStore.AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token)
        {
            var capture = request.RunId == target && request.Purpose == DagRunLeasePurposeV1.Admission &&
                Interlocked.CompareExchange(ref armed, 2, 1) == 1;
            if (capture)
            {
                BeforeAcquire.TrySetResult();
                await ReleaseAcquire.Task.WaitAsync(token);
            }
            var result = await Inner.AcquireDagRunLeaseAsync(request, token);
            if (capture) Grant.TrySetResult(result);
            return result;
        }
    }
}
