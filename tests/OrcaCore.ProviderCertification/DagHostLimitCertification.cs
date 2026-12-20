using System.Collections.Concurrent;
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
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task LowerHostLimitPreservesExistingSlotsAsync(Func<IServiceCollection> provider, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        token = timeout.Token;
        var release = WorkflowEventContract.Create(EventName.Create("host-limit-release"), EventContractVersion.Initial);
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Wait(release, state => CorrelationId.Create($"host-limit-{state.Value}"))
            .End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var thirdMaps = 0;
        for (var i = 0; i < 3; i++)
        {
            var ordinal = i;
            graph.Node(DagNodeId.Create($"node-{i}"), child.Reference).MapInput(_ =>
            {
                if (ordinal == 2) Interlocked.Increment(ref thirdMaps);
                return ordinal;
            });
        }
        var plan = graph.Build();
        var waits = new ConcurrentDictionary<string, TaskCompletionSource<WorkflowWaitRegisteredEvent>>();
        var joins = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var passSignals = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var passPhase = -1;
        var passCount = 0;
        Guid target = default;
        TaskCompletionSource<WorkflowWaitRegisteredEvent> WaitSignal(string key) => waits.GetOrAdd(key,
            _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        void Observe(ProviderCommitBatch batch)
        {
            foreach (var wait in batch.Events.OfType<WorkflowWaitRegisteredEvent>())
                WaitSignal(wait.CorrelationId.Value).TrySetResult(wait);
            foreach (var record in batch.DagRun?.Records ?? [])
                if (record.RunId == target && record.Kind == DagRunRecordKindV1.ChildJoined)
                    foreach (var node in record.ChangedNodes.Where(node => node.Ordinal < 2 && node.State == DagNodeStateV1.Succeeded))
                        joins[node.Ordinal].TrySetResult();
        }
        LimitProbe Probe(bool replacement) => new()
        {
            AfterAppend = Observe,
            BeforeDiscovery = replacement ? _ =>
            {
                var phase = Volatile.Read(ref passPhase);
                if (phase >= 0 && Interlocked.Increment(ref passCount) == 2) passSignals[phase].TrySetResult();
                return Task.CompletedTask;
            } : null
        };
        async Task ObservePassAsync(int phase)
        {
            Interlocked.Exchange(ref passCount, 0);
            Volatile.Write(ref passPhase, phase);
            await passSignals[phase].Task.WaitAsync(token);
            Volatile.Write(ref passPhase, -1);
        }
        async Task<WorkflowWaitRegisteredEvent> ParkedAsync(int ordinal) =>
            await WaitSignal($"host-limit-{ordinal}").Task.WaitAsync(token);
        async Task AssertParkedAsync(IServiceProvider services, WorkflowWaitRegisteredEvent wait)
        {
            var projection = (await services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(wait.InstanceId, token)).Value;
            Assert.Equal(WorkflowInstanceStatus.Waiting, projection.Status);
            var active = Assert.Single(projection.ActiveWaits);
            Assert.Equal(wait.WaitId, active.WaitId);
            Assert.Equal(wait.CorrelationId, active.CorrelationId);
        }
        async Task ResumeAsync(IServiceProvider services, WorkflowWaitRegisteredEvent wait)
        {
            var message = WorkflowInboundEvent.Create(release, EventId.Create("host-limit-" + wait.InstanceId.Value.ToString("D")),
                wait.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(wait.InstanceId));
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token));
        }

        var firstProbe = Probe(false);
        using var first = FacadeHost(provider(), firstProbe, child, dagLimit: 2);
        firstProbe.Inbox = first.Services.GetRequiredService<IWorkflowInboxStore>();
        var original = first.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        await first.StartAsync(token);
        DagRunId runId;
        WorkflowWaitRegisteredEvent zero;
        WorkflowWaitRegisteredEvent one;
        try
        {
            var run = (await original.StartOrGetAsync(7, StartIdempotencyKey.Create("host-limit-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            runId = run.RunId;
            target = runId.Value;
            zero = await ParkedAsync(0);
            one = await ParkedAsync(1);
            await AssertParkedAsync(first.Services, zero);
            await AssertParkedAsync(first.Services, one);
            var initial = await FacadeReadAsync(firstProbe.Inner, target, token);
            Assert.Equal(new[] { DagNodeStateV1.StartAuthorized, DagNodeStateV1.StartAuthorized, DagNodeStateV1.Ready }, initial.Nodes.Select(node => node.State));
            Assert.Equal(0, Volatile.Read(ref thirdMaps));
        }
        finally { await StopFacadeHost(first); }

        var secondProbe = Probe(true);
        using var second = FacadeHost(provider().AddOrcaCoreEventReader(release), secondProbe, child, dagLimit: 1);
        secondProbe.Inbox = second.Services.GetRequiredService<IWorkflowInboxStore>();
        var replacement = second.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var markerMappings = 0;
        var markerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var markerGraph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        markerGraph.Node(DagNodeId.Create("marker"), child.Reference).MapInput(_ =>
        { Interlocked.Increment(ref markerMappings); markerEntered.TrySetResult(); return 99; });
        var markerDefinition = second.Services.GetRequiredService<IDagDefinitionRegistry>().Register(markerGraph.Build()).GetHandleOrThrow();
        await second.StartAsync(token);
        try
        {
            var run = await replacement.GetRunAsync(runId, token);
            await ObservePassAsync(0);
            await AssertParkedAsync(second.Services, zero);
            await AssertParkedAsync(second.Services, one);
            Assert.Equal(0, Volatile.Read(ref thirdMaps));
            var reopened = await FacadeReadAsync(secondProbe.Inner, target, token);
            Assert.Equal(zero.InstanceId, reopened.Nodes[0].ChildInstanceId);
            Assert.Equal(one.InstanceId, reopened.Nodes[1].ChildInstanceId);
            Assert.Equal(DagNodeStateV1.Ready, reopened.Nodes[2].State);
            await ResumeAsync(second.Services, zero);
            await joins[0].Task.WaitAsync(token);
            await ObservePassAsync(1);
            var marker = (await markerDefinition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("host-limit-marker-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            await markerEntered.Task.WaitAsync(token);
            Assert.Equal(1, Volatile.Read(ref markerMappings));
            var afterOne = await FacadeReadAsync(secondProbe.Inner, target, token);
            Assert.Equal(DagNodeStateV1.Succeeded, afterOne.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.StartAuthorized, afterOne.Nodes[1].State);
            Assert.Equal(one.InstanceId, afterOne.Nodes[1].ChildInstanceId);
            Assert.Equal(DagNodeStateV1.Ready, afterOne.Nodes[2].State);
            Assert.Null(afterOne.Nodes[2].Input);
            Assert.Null(afterOne.Nodes[2].ChildInstanceId);
            Assert.Equal(0, Volatile.Read(ref thirdMaps));
            await AssertParkedAsync(second.Services, one);
            await ResumeAsync(second.Services, one);
            await joins[1].Task.WaitAsync(token);
            var two = await ParkedAsync(2);
            await AssertParkedAsync(second.Services, two);
            Assert.Equal(1, Volatile.Read(ref thirdMaps));
            await ResumeAsync(second.Services, two);
            var terminal = await run.WaitForTerminalAsync(token);
            Assert.Equal(DagRunStatus.Succeeded, terminal.Status);
            Assert.Equal(zero.InstanceId, terminal.Nodes[0].ChildInstanceId);
            Assert.Equal(one.InstanceId, terminal.Nodes[1].ChildInstanceId);
            Assert.Equal(two.InstanceId, terminal.Nodes[2].ChildInstanceId);
            var tail = await secondProbe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(target), StreamVersion.Empty, token);
            Assert.Equal(new[] { 0, 1, 2 }, tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes).Ordinal));
            Assert.Equal(1, Volatile.Read(ref thirdMaps));
            _ = marker;
        }
        finally { await StopFacadeHost(second); }
    }

    // The command processor discovers inbox capability on the decorated event store.
    private class LimitProbe : DagEventStoreProbe, IWorkflowInboxStore
    {
        internal IWorkflowInboxStore Inbox { get; set; } = null!;
        public Task<InboxAcceptanceCommitResult> AcceptAsync(InboxAcceptance value, CancellationToken token) => Inbox.AcceptAsync(value, token);
        public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(InboxDefinitionFanoutAcceptance value, CancellationToken token) => Inbox.AcceptDefinitionFanoutAsync(value, token);
        public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(InboxStartOrDeliverAcceptance value, CancellationToken token) => Inbox.AcceptStartOrDeliverAsync(value, token);
        public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) => Inbox.GetStartIntentAsync(key, token);
        public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) => Inbox.GetByEventIdAsync(id, token);
        public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) => Inbox.GetAsync(instance, id, token);
        public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(EventId id, CancellationToken token) => Inbox.ListDefinitionFanoutTargetsAsync(id, token);
        public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) => Inbox.GetMatchSnapshotAsync(request, token);
        public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int count, CancellationToken token) => Inbox.ListReceivedAsync(after, count, token);
        public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset eligible, int count, CancellationToken token) => Inbox.ListHandoffRetriesAsync(eligible, count, token);
        public Task MarkPoisonedAsync(EventId id, InboxRecordState state, string code, string? detail, CancellationToken token) => Inbox.MarkPoisonedAsync(id, state, code, detail, token);
    }
}
