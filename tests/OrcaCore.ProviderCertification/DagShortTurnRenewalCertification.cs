using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting.Tests;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task RetainShortTurnWhileJoinQueuesAsync(Func<IServiceCollection> provider,
        Func<DateTimeOffset> now, Action<TimeSpan> advance, Action<IServiceProvider>? configureClock, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        token = timeout.Token;
        var releaseEvent = WorkflowEventContract.Create(EventName.Create("short-turn-release"), EventContractVersion.Initial);
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Wait(releaseEvent, state => CorrelationId.Create($"short-turn-{state.Value}"))
            .End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create("root"), child.Reference).MapInput(_ => 10);
        using var releaseMapper = new ManualResetEventSlim();
        var mapperEntered = NewSignal();
        var mapperCalls = 0;
        var independent = graph.Node(DagNodeId.Create("independent"), child.Reference).MapInput(_ =>
        {
            Interlocked.Increment(ref mapperCalls);
            mapperEntered.TrySetResult();
            releaseMapper.Wait(token);
            return 11;
        });
        var plan = graph.Build();
        var waits = new[] { new TaskCompletionSource<WorkflowWaitRegisteredEvent>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<WorkflowWaitRegisteredEvent>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var rootAdmitted = NewSignal();
        var rootReleased = NewSignal();
        var rootJoined = NewSignal();
        var terminalCommitted = NewSignal();
        Guid target = default;
        // The scheduler has a fake outbox, but independent expired-owner discovery
        // can still register the child wait there. Only the worker can perform the
        // remote join being tested. Keep every queue, renewal and join assertion.
        void ObserveWaits(ProviderCommitBatch batch)
        {
            foreach (var wait in batch.Events.OfType<WorkflowWaitRegisteredEvent>())
            {
                if (wait.CorrelationId.Value == "short-turn-10") waits[0].TrySetResult(wait);
                if (wait.CorrelationId.Value == "short-turn-11") waits[1].TrySetResult(wait);
            }
        }

        var schedulerProbe = new RenewalAdmissionProbe
        {
            AfterAppend = batch =>
            {
                ObserveWaits(batch);
                if (batch.DagRun?.Records.FirstOrDefault(record => record.Kind == DagRunRecordKindV1.Created) is { } created)
                    target = created.RunId;
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.InputAdmitted &&
                    record.ChangedNodes.Any(node => node.Ordinal == 0)) == true) rootAdmitted.TrySetResult();
            },
            AfterLeaseRelease = fence =>
            {
                if (fence.RunId == target && rootAdmitted.Task.IsCompleted) rootReleased.TrySetResult();
            }
        };
        var workerProbe = new RenewalJoinProbe
        {
            AfterAppend = batch =>
            {
                ObserveWaits(batch);
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.ChildJoined &&
                    record.ChangedNodes.Any(node => node.Ordinal == 0 && node.State == DagNodeStateV1.Succeeded)) == true)
                    rootJoined.TrySetResult();
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.Terminal &&
                    record.State == DagRunStateV1.Succeeded) == true) terminalCommitted.TrySetResult();
            }
        };
        using var scheduler = FacadeHost(provider().AddSingleton<IWorkflowOutboxStore>(new FakeWorkflowEventStore()),
            schedulerProbe, child, dagLimit: 2);
        using var worker = FacadeHost(provider(), workerProbe, child, dagLimit: null);
        workerProbe.Inbox = worker.Services.GetRequiredService<IWorkflowInboxStore>();
        configureClock?.Invoke(scheduler.Services);
        configureClock?.Invoke(worker.Services);
        var definition = scheduler.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        await worker.StartAsync(token);
        await scheduler.StartAsync(token);
        try
        {
            var run = (await definition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("short-turn-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            var root = await waits[0].Task.WaitAsync(token);
            await rootReleased.Task.WaitAsync(token);
            await mapperEntered.Task.WaitAsync(token);
            schedulerProbe.Arm(target);
            workerProbe.Target = target;
            releaseMapper.Set();
            var grant = await schedulerProbe.Grant.Task.WaitAsync(token);
            Assert.Equal(DagRunLeaseOutcomeV1.Granted, grant.Outcome);
            var fence = Assert.IsType<DagRunFenceV1>(grant.Fence);
            var held = await schedulerProbe.HeldAppend.Task.WaitAsync(token);
            Assert.Equal(fence, held.DagRun!.Fence);
            Assert.Equal(grant.CurrentVersion, held.ExpectedVersion);
            Assert.Equal(1, Volatile.Read(ref mapperCalls));
            async Task ResumeAsync(WorkflowWaitRegisteredEvent wait)
            {
                var inbound = WorkflowInboundEvent.Create(releaseEvent, EventId.Create("short-turn-" + wait.InstanceId.Value.ToString("D")),
                    wait.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(wait.InstanceId));
                Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await worker.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token));
            }
            await ResumeAsync(root);
            var queued = await workerProbe.Queued.Task.WaitAsync(token);
            Assert.Equal(DagRunLeaseOutcomeV1.Queued, queued.Result.Outcome);
            Assert.Equal(DagRunLeasePurposeV1.ChildJoin, queued.Request.Purpose);
            Assert.NotNull(queued.Result.QueueSequence);
            var stream = WorkflowStreamId.ForDagRun(target);
            var before = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Single(before, record => record.Kind == DagRunRecordKindV1.InputAdmitted);
            Assert.DoesNotContain(before, record => record.Kind == DagRunRecordKindV1.ChildJoined);
            var previousExpiry = Assert.IsType<DateTimeOffset>(grant.ExpiresAt);
            var hardDeadline = Assert.IsType<DateTimeOffset>(grant.HardDeadline);
            for (var i = 0; i < 2; i++)
            {
                await schedulerProbe.RenewEntered[i].Task.WaitAsync(token);
                Assert.True(now() < previousExpiry);
                advance(TimeSpan.FromSeconds(4));
                Assert.True(now() < previousExpiry);
                Assert.True(now() < hardDeadline);
                schedulerProbe.RenewPermit[i].TrySetResult();
                var renewal = await schedulerProbe.Renewed[i].Task.WaitAsync(token);
                Assert.Equal(fence.OwnerId, renewal.Request.OwnerId);
                Assert.Equal(fence.RequestId, renewal.Request.RequestId);
                Assert.Equal(fence.Token, renewal.Request.ExpectedFence);
                Assert.Equal(DagRunLeaseOutcomeV1.Granted, renewal.Result.Outcome);
                Assert.Equal(fence, renewal.Result.Fence);
                Assert.Equal(hardDeadline, renewal.Result.HardDeadline);
                Assert.True(renewal.Result.ExpiresAt > previousExpiry);
                Assert.True(renewal.Result.ExpiresAt <= hardDeadline);
                previousExpiry = renewal.Result.ExpiresAt!.Value;
            }
            Assert.False(rootJoined.Task.IsCompleted);
            var stillHeld = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Equal(before.Select(record => (record.StreamVersion, record.Kind)),
                stillHeld.Select(record => (record.StreamVersion, record.Kind)));
            schedulerProbe.ReleaseAppend.TrySetResult();
            var append = await schedulerProbe.AppendResult.Task.WaitAsync(token);
            Assert.True(append.IsSuccess);
            var released = await schedulerProbe.Released.Task.WaitAsync(token);
            Assert.Equal(DagRunLeaseOutcomeV1.Released, released.Outcome);
            var acquired = await workerProbe.Granted.Task.WaitAsync(token);
            Assert.Equal(queued.Request.RequestId, acquired.Request.RequestId);
            Assert.Equal(queued.Request.OwnerId, acquired.Request.OwnerId);
            Assert.Equal(queued.Result.QueueSequence, acquired.Result.QueueSequence);
            Assert.True(acquired.Result.Fence!.Token > fence.Token);
            await rootJoined.Task.WaitAsync(token);
            var higher = await waits[1].Task.WaitAsync(token);
            await ResumeAsync(higher);
            await terminalCommitted.Task.WaitAsync(token);
            Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(token)).Status);
            Assert.Equal(new DagNodeOutputResult<int>.Available(11), await run.GetOutputAsync(independent, token));
            Assert.Equal(1, Volatile.Read(ref mapperCalls));
            var tail = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Equal(new[] { 0, 1 }, tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes).Ordinal));
            var highAdmission = Assert.Single(tail, record => record.Kind == DagRunRecordKindV1.InputAdmitted &&
                record.ChangedNodes.Any(node => node.Ordinal == 1));
            var join = Assert.Single(tail, record => record.Kind == DagRunRecordKindV1.ChildJoined &&
                record.ChangedNodes.Any(node => node.Ordinal == 0));
            Assert.True(highAdmission.StreamVersion.Value < join.StreamVersion.Value);
        }
        finally
        {
            releaseMapper.Set();
            schedulerProbe.ReleaseAppend.TrySetResult();
            foreach (var permit in schedulerProbe.RenewPermit) permit.TrySetResult();
            await StopFacadeHost(scheduler);
            await StopFacadeHost(worker);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class RenewalAdmissionProbe : DagEventStoreProbe, IWorkflowEventStore
    {
        private Guid target;
        private int armed;
        private int renewCount;
        internal TaskCompletionSource<DagRunLeaseResultV1> Grant { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ProviderCommitBatch> HeldAppend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseAppend { get; } = NewSignal();
        internal TaskCompletionSource<Result<AppendEventsResult>> AppendResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<DagRunLeaseResultV1> Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource[] RenewEntered { get; } = [NewSignal(), NewSignal()];
        internal TaskCompletionSource[] RenewPermit { get; } = [NewSignal(), NewSignal()];
        internal TaskCompletionSource<(DagRunLeaseRequestV1 Request, DagRunLeaseResultV1 Result)>[] Renewed { get; } =
            [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        internal void Arm(Guid run) { target = run; Volatile.Write(ref armed, 1); }
        async Task<DagRunLeaseResultV1> IWorkflowEventStore.AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token)
        {
            var result = await Inner.AcquireDagRunLeaseAsync(request, token);
            if (request.RunId == target && request.Purpose == DagRunLeasePurposeV1.Admission &&
                result.Outcome == DagRunLeaseOutcomeV1.Granted && Interlocked.CompareExchange(ref armed, 2, 1) == 1)
                Grant.TrySetResult(result);
            return result;
        }
        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var capture = Grant.Task.IsCompletedSuccessfully && batch.DagRun is { } dag && dag.Fence == Grant.Task.Result.Fence &&
                dag.Records.Any(record => record.Kind == DagRunRecordKindV1.InputAdmitted && record.ChangedNodes.Any(node => node.Ordinal == 1));
            if (capture)
            {
                HeldAppend.TrySetResult(batch);
                await ReleaseAppend.Task.WaitAsync(token);
            }
            var result = await base.AppendAsync(batch, token);
            if (capture) AppendResult.TrySetResult(result);
            return result;
        }
        async Task<DagRunLeaseResultV1> IWorkflowEventStore.RenewDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token)
        {
            var capture = Grant.Task.IsCompletedSuccessfully && request.RunId == target &&
                request.RequestId == Grant.Task.Result.Fence!.RequestId;
            var index = capture ? Interlocked.Increment(ref renewCount) - 1 : -1;
            if (index is >= 0 and < 2)
            {
                RenewEntered[index].TrySetResult();
                await RenewPermit[index].Task.WaitAsync(token);
            }
            var result = await Inner.RenewDagRunLeaseAsync(request, token);
            if (index is >= 0 and < 2) Renewed[index].TrySetResult((request, result));
            return result;
        }
        async Task<DagRunLeaseResultV1> IWorkflowEventStore.ReleaseDagRunLeaseAsync(DagRunFenceV1 fence, CancellationToken token)
        {
            var result = await Inner.ReleaseDagRunLeaseAsync(fence, token);
            AfterLeaseRelease?.Invoke(fence);
            if (Grant.Task.IsCompletedSuccessfully && fence == Grant.Task.Result.Fence) Released.TrySetResult(result);
            return result;
        }
    }

    private sealed class RenewalJoinProbe : LimitProbe, IWorkflowEventStore
    {
        internal Guid Target { get; set; }
        internal TaskCompletionSource<(DagRunLeaseRequestV1 Request, DagRunLeaseResultV1 Result)> Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<(DagRunLeaseRequestV1 Request, DagRunLeaseResultV1 Result)> Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<DagRunLeaseResultV1> IWorkflowEventStore.AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token)
        {
            var result = await Inner.AcquireDagRunLeaseAsync(request, token);
            if (request.RunId == Target && request.Purpose == DagRunLeasePurposeV1.ChildJoin)
            {
                if (result.Outcome == DagRunLeaseOutcomeV1.Queued) Queued.TrySetResult((request, result));
                if (result.Outcome == DagRunLeaseOutcomeV1.Granted) Granted.TrySetResult((request, result));
            }
            return result;
        }
    }
}
