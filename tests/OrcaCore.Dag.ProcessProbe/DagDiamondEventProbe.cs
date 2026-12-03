using System.Collections.Concurrent;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;

namespace OrcaCore.Dag.ProcessProbe;

internal sealed record ParkedChild(InstanceId InstanceId, WaitId WaitId, CorrelationId CorrelationId);

// Preserve the provider's inbox capability when the command processor sees the decorated store.
internal sealed class DagDiamondEventProbe(IWorkflowEventStore inner, IWorkflowInboxStore inbox) : IWorkflowEventStore, IWorkflowInboxStore
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ParkedChild>> registeredWaits = new();
    private readonly ConcurrentDictionary<(Guid, int), TaskCompletionSource> joined = new();
    private DiscoveryWitness? discovery;
    private CompletionRace? completionRace;
    private int visitedParkedRun;

    internal IWorkflowEventStore Inner => inner;
    internal Action<ProviderCommitBatch>? AfterCommit { get; init; }
    internal Func<ProviderCommitBatch, CancellationToken, Task>? BeforeCommitAsync { get; init; }
    internal Func<ProviderCommitBatch, CancellationToken, Task>? AfterCommitAsync { get; init; }
    internal Func<WorkflowStreamId, CancellationToken, Task>? BeforeDagReadAsync { get; init; }
    internal Func<DagRunSubscriptionV1, DagRunSubscribeResultV1, CancellationToken, Task>? AfterSubscribeAsync { get; init; }
    internal bool SkipObserverMaintenance { get; init; }
    internal bool VisitedParkedRun => Volatile.Read(ref visitedParkedRun) != 0;

    internal Task<ParkedChild> WaitRegisteredAsync(string correlation, CancellationToken token) =>
        WaitSignal(correlation).Task.WaitAsync(token);

    internal Task JoinedAsync(Guid run, int ordinal, CancellationToken token) =>
        JoinSignal(run, ordinal).Task.WaitAsync(token);

    internal void ObserveDiscovery(Guid parkedRun, long version, Guid marker) =>
        discovery = new DiscoveryWitness(parkedRun, version, marker);

    internal CompletionRace SynchronizeCompletionAppends(InstanceId left, InstanceId right)
    {
        var race = new CompletionRace(left, right);
        Volatile.Write(ref completionRace, race);
        return race;
    }

    public async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
    {
        if (BeforeCommitAsync is { } beforeCommit) await beforeCommit(batch, token);
        if (Volatile.Read(ref completionRace) is { } race)
            await race.BeforeAppendAsync(batch, token);
        var result = await inner.AppendAsync(batch, token);
        if (result.IsFailure) return result;
        AfterCommit?.Invoke(batch);
        if (AfterCommitAsync is { } afterCommit) await afterCommit(batch, token);
        foreach (var wait in batch.Events.OfType<WorkflowWaitRegisteredEvent>())
            WaitSignal(wait.CorrelationId.Value).TrySetResult(new ParkedChild(wait.InstanceId, wait.WaitId, wait.CorrelationId));
        foreach (var record in batch.DagRun?.Records ?? [])
            if (record.Kind == DagRunRecordKindV1.ChildJoined)
                foreach (var node in record.ChangedNodes.Where(node => node.State == DagNodeStateV1.Succeeded))
                    JoinSignal(record.RunId, node.Ordinal).TrySetResult();
        return result;
    }

    public async Task<IReadOnlyList<DagRunDiscoveryV1>> ListRecoverableDagRunsAsync(DagRunDiscoveryRequestV1 request, CancellationToken token)
    {
        var page = await inner.ListRecoverableDagRunsAsync(request, token);
        if (discovery is { } witness)
        {
            var parked = page.FirstOrDefault(row => row.RunId == witness.Run && row.StreamVersion.Value == witness.Version);
            var marker = page.FirstOrDefault(row => row.RunId == witness.Marker);
            if (parked is not null && marker is not null && parked.CreationSequence < marker.CreationSequence)
                witness.OrderedPageRead.TrySetResult();
        }
        return page;
    }

    public async Task<Option<DagRunCheckpointV1>> LoadDagRunCheckpointAsync(WorkflowStreamId id, CancellationToken token)
    {
        if (BeforeDagReadAsync is { } beforeRead) await beforeRead(id, token);
        var result = await inner.LoadDagRunCheckpointAsync(id, token);
        if (discovery is { } witness && witness.OrderedPageRead.Task.IsCompletedSuccessfully &&
            id.DagRunId == witness.Run && result.HasValue && result.Value.StreamVersion.Value == witness.Version)
            Volatile.Write(ref visitedParkedRun, 1);
        return result;
    }

    public Task<Option<CheckpointWrite>> LoadCheckpointAsync(InstanceId id, CancellationToken token) => inner.LoadCheckpointAsync(id, token);
    public Task<IReadOnlyList<WorkflowEvent>> LoadTailAsync(WorkflowStreamId id, StreamVersion version, CancellationToken token) =>
        inner.LoadTailAsync(id, version, token);
    public Task<Option<DagRunDiscoveryV1>> GetDagRunByStartKeyAsync(DagRunStartKeyV1 key, CancellationToken token) =>
        inner.GetDagRunByStartKeyAsync(key, token);
    public Task<IReadOnlyList<DagRunRecordV1>> LoadDagRunTailAsync(WorkflowStreamId id, StreamVersion version, CancellationToken token) =>
        inner.LoadDagRunTailAsync(id, version, token);
    public Task<DagRunLeaseResultV1> AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token) =>
        inner.AcquireDagRunLeaseAsync(request, token);
    public Task<DagRunLeaseResultV1> RenewDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token) =>
        inner.RenewDagRunLeaseAsync(request, token);
    public Task<DagRunLeaseResultV1> ReleaseDagRunLeaseAsync(DagRunFenceV1 fence, CancellationToken token) =>
        inner.ReleaseDagRunLeaseAsync(fence, token);
    public Task CancelDagRunLeaseRequestAsync(Guid run, Guid owner, Guid request, CancellationToken token) =>
        inner.CancelDagRunLeaseRequestAsync(run, owner, request, token);
    public async Task<DagRunSubscribeResultV1> SubscribeDagRunAsync(DagRunSubscriptionV1 subscription, CancellationToken token)
    {
        var result = await inner.SubscribeDagRunAsync(subscription, token);
        if (AfterSubscribeAsync is { } afterSubscribe) await afterSubscribe(subscription, result, token);
        return result;
    }
    public Task UnsubscribeDagRunAsync(Guid subscription, Guid host, CancellationToken token) =>
        inner.UnsubscribeDagRunAsync(subscription, host, token);
    public Task<int> PruneExpiredDagRunObserversAsync(int maxCount, CancellationToken token) =>
        SkipObserverMaintenance ? Task.FromResult(0) : inner.PruneExpiredDagRunObserversAsync(maxCount, token);

    public Task<InboxAcceptanceCommitResult> AcceptAsync(InboxAcceptance acceptance, CancellationToken token) => inbox.AcceptAsync(acceptance, token);
    public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(InboxDefinitionFanoutAcceptance acceptance, CancellationToken token) =>
        inbox.AcceptDefinitionFanoutAsync(acceptance, token);
    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(InboxStartOrDeliverAcceptance acceptance, CancellationToken token) =>
        inbox.AcceptStartOrDeliverAsync(acceptance, token);
    public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) =>
        inbox.GetStartIntentAsync(key, token);
    public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) => inbox.GetByEventIdAsync(id, token);
    public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) => inbox.GetAsync(instance, id, token);
    public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(EventId id, CancellationToken token) =>
        inbox.ListDefinitionFanoutTargetsAsync(id, token);
    public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) =>
        inbox.GetMatchSnapshotAsync(request, token);
    public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int count, CancellationToken token) =>
        inbox.ListReceivedAsync(after, count, token);
    public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset eligibleAt, int count, CancellationToken token) =>
        inbox.ListHandoffRetriesAsync(eligibleAt, count, token);
    public Task MarkPoisonedAsync(EventId id, InboxRecordState expected, string code, string? detail, CancellationToken token) =>
        inbox.MarkPoisonedAsync(id, expected, code, detail, token);
    public Task MarkPoisonedAsync(InboxRecordIdentity identity, InboxRecordState expected, string code, string? detail, CancellationToken token) =>
        inbox.MarkPoisonedAsync(identity, expected, code, detail, token);
    public Task RecordHandoffFailureAsync(EventId id, InboxRecordState expected, int failureCount, int maxFailures,
        DateTimeOffset retryAt, string code, string? detail, CancellationToken token) =>
        inbox.RecordHandoffFailureAsync(id, expected, failureCount, maxFailures, retryAt, code, detail, token);
    public Task RecordHandoffFailureAsync(InboxRecordIdentity identity, InboxRecordState expected, int failureCount, int maxFailures,
        DateTimeOffset retryAt, string code, string? detail, CancellationToken token) =>
        inbox.RecordHandoffFailureAsync(identity, expected, failureCount, maxFailures, retryAt, code, detail, token);

    private TaskCompletionSource<ParkedChild> WaitSignal(string correlation) =>
        registeredWaits.GetOrAdd(correlation, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private TaskCompletionSource JoinSignal(Guid run, int ordinal) =>
        joined.GetOrAdd((run, ordinal), static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    private sealed record DiscoveryWitness(Guid Run, long Version, Guid Marker)
    {
        internal TaskCompletionSource OrderedPageRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class CompletionRace(InstanceId left, InstanceId right)
    {
        private readonly TaskCompletionSource leftWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource rightWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task BothWaiting => Task.WhenAll(leftWaiting.Task, rightWaiting.Task);
        internal void Release() => release.TrySetResult();

        internal async Task BeforeAppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            if (batch.Events.FirstOrDefault(workflowEvent => workflowEvent is WorkflowCompletedEvent) is not { } terminal) return;
            var waiting = terminal.InstanceId.Equals(left) ? leftWaiting : terminal.InstanceId.Equals(right) ? rightWaiting : null;
            if (waiting is null) return;
            waiting.TrySetResult();
            await release.Task.WaitAsync(token);
        }
    }
}
