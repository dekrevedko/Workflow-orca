using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;

namespace OrcaCore.Providers.InMemory;

internal sealed partial class InMemoryWorkflowProvider : IWorkerInboxSelection, IWorkerRecoverySelection, IWorkerBacklog
{
    private static WorkerActivation? RestoreActivation(CheckpointWrite checkpoint)
    {
        if (checkpoint.ContentType != DurableExecutionEnvelopeV2.ContentType) return null;
        try
        {
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            if (envelope.EnvelopeVersion != DurableExecutionEnvelopeV2.CurrentVersion ||
                envelope.InstanceId?.Value != checkpoint.InstanceId.Value ||
                envelope.PlanBinding?.DefinitionId is null || envelope.PlanBinding.DefinitionVersion is null ||
                envelope.PlanBinding.PlanFingerprint is null || envelope.OwnedObligations is null ||
                envelope.OwnedObligations.Any(o => o is null)) return null;
            return WorkerActivation.From(envelope);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidDataException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    // A legacy writer can append without an owner. Reading its proof must not
    // enroll an unmanaged stream in the execution-authority protocol.
    private WorkerActivation? Binding(StoredOutboxRecord stored)
    {
        var current = authorities.GetValueOrDefault(stored.InstanceId.Value)?.Activation;
        if (current is not null || stored.Write.WorkerInstanceId.HasValue) return current;
        if (checkpoints.TryGetValue(stored.InstanceId, out var checkpoint)) return RestoreActivation(checkpoint);
        return streams.GetValueOrDefault(new(stored.InstanceId))?.FirstOrDefault() is WorkflowStartedEvent start
            ? WorkerActivation.From(start) : null;
    }

    private bool CanClaim(StoredOutboxRecord stored, WorkerCapabilities? worker, DateTimeOffset now)
    {
        var row = stored.Write;
        if (row.WorkerWriterKey is { } writer && worker?.Writers.Contains(writer) != true) return false;
        if (row.Kind != OutboxKinds.Continue) return RecoveryRules.CanClaim(row, worker, now);
        if (worker is null) return row.WorkerInstanceId is null;
        var instance = stored.InstanceId.Value;
        return (row.WorkerInstanceId is null || row.WorkerInstanceId == instance) &&
            !(row.RetryNotBefore > now) && (row.Destination is null || row.Destination == worker.Destination) &&
            (worker.Partition is null || authorities.GetValueOrDefault(instance)?.Partition is not { } partition ||
                worker.Partition == partition) && Binding(stored) is { } activation &&
            worker.CanExecute(activation);
    }

    public Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities,
        long after, int limit, DateTimeOffset? retryAt, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            capabilities.EnsureIncarnation(incarnation);
            var pending = DeliveryRecords().Where(row => row.State == InboxRecordState.Received &&
                (row.InstanceId is not null ||
                 row.Envelope?.Route is not { Kind: InboxRouteKinds.StartOrDeliver,
                     DefinitionId: { } id, DefinitionVersion: { } version } ||
                 capabilities.Definitions.Contains(WorkerCapabilities.DefinitionKey(id.Value, version.Value))));
            var selected = retryAt is { } now
                ? pending.Where(row => row.HandoffFailureCount > 0 && row.HandoffRetryNotBefore <= now)
                    .OrderBy(row => row.HandoffRetryNotBefore).ThenBy(row => row.AcceptanceSequence)
                : pending.Where(row => row.AcceptanceSequence > after).OrderBy(row => row.AcceptanceSequence);
            return Task.FromResult<IReadOnlyList<InboxRecord>>(selected
                .ThenBy(row => row.EventId.Value, StringComparer.Ordinal)
                .Take(limit).Select(InboxStoreRules.CloneInboxRecord).ToArray());
        }
    }

    public ValueTask<IReadOnlyList<Guid>> DiscoverEligibleAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token, Guid? after = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            capabilities.EnsureIncarnation(incarnation);
            var now = ClaimNow();
            return ValueTask.FromResult<IReadOnlyList<Guid>>(authorities.Values
                .Where(row => row.NextRecoveryAt <= now && (after is null || row.Instance.CompareTo(after.Value) > 0) &&
                    capabilities.CanRecover(row, row.Activation, now))
                .OrderBy(row => row.Instance)
                .Take(limit).Select(row => row.Instance).ToArray());
        }
    }

    public Task<IReadOnlyList<WorkerBacklog>> ReadBacklogAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            capabilities.EnsureIncarnation(incarnation);
            var now = ClaimNow();
            var rows = outbox.Values.Where(r => r.State is OutboxRecordState.Pending or OutboxRecordState.Retryable)
                .Where(r => r.Write.Kind == OutboxKinds.Continue || r.Write.WorkerWriterKey is not null)
                .Select(r => new WorkerBacklog(r.Write.WorkerWriterKey is null ? OutboxKinds.Continue : "publish",
                    r.Write.WorkerInstanceId is { } target && target != r.InstanceId.Value ? "target-mismatch" :
                        r.Write.WorkerWriterKey ?? Binding(r)?.Definition ?? "missing",
                    r.Write.WorkerWriterKey is { } writer
                        ? capabilities.Writers.Contains(writer) &&
                            (r.Write.Destination is null || r.Write.Destination == capabilities.Destination)
                        : CanClaim(r, capabilities, now), 1, r.Write.WorkerEnqueuedAt));
            var starts = DeliveryRecords().Where(row => row.InstanceId is null && row.State == InboxRecordState.Received &&
                row.Envelope?.Route.Kind == InboxRouteKinds.StartOrDeliver)
                .Select(row =>
                {
                    var route = row.Envelope!.Route;
                    var key = WorkerCapabilities.DefinitionKey(route.DefinitionId!.Value, route.DefinitionVersion!.Value);
                    return new WorkerBacklog("start", key, capabilities.Definitions.Contains(key), 1, row.AcceptedAt);
                });
            var subscribers = from row in definitionFanoutTargets.Values
                              where row.State == InboxRecordState.Received && row.Route?.Kind == InboxRouteKinds.SubscriptionTarget
                              let activation = authorities.GetValueOrDefault(row.InstanceId!.Value)?.Activation
                              let name = activation?.Definition ?? "missing"
                              let eligible = activation is not null && capabilities.CanExecute(activation)
                              select new WorkerBacklog("subscription", name, eligible, 1, row.AcceptedAt);
            return Task.FromResult<IReadOnlyList<WorkerBacklog>>(rows.Concat(starts).Concat(subscribers)
                .GroupBy(r => (r.Lane, Key: limit == 0 ? "" : r.Key, r.Eligible))
                .Select(g => new WorkerBacklog(g.Key.Lane, g.Key.Key, g.Key.Eligible, g.LongCount(), g.Min(r => r.Oldest)))
                .OrderBy(r => r.Oldest).ThenBy(r => r.Key, StringComparer.Ordinal)
                .Take(limit == 0 ? 8 : limit).ToArray());
        }
    }
}
