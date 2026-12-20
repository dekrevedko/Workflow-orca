using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;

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

    private bool CanClaim(OutboxWrite row, WorkerCapabilities? worker)
    {
        if (row.WorkerWriterKey is { } writer) return worker?.Writers.Contains(writer) == true;
        if (row.WorkerInstanceId is not { } instance) return true;
        return worker is not null && authorities.TryGetValue(instance, out var state) &&
            state.Activation is { } activation &&
            (worker.Partition is null || state.Partition is null || worker.Partition == state.Partition) &&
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
                .Take(limit).Select(CloneInboxRecord).ToArray());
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
            var rows = outbox.Values.Where(r => r.State is OutboxRecordState.Pending or OutboxRecordState.Retryable)
                .Select(r => r.Write).Where(w => w.WorkerInstanceId.HasValue || w.WorkerWriterKey is not null)
                .Select(w => new WorkerBacklog(w.WorkerWriterKey is null ? OutboxKinds.Continue : "publish",
                    w.WorkerWriterKey ?? authorities.GetValueOrDefault(w.WorkerInstanceId!.Value)?.Activation?.Definition ?? "missing",
                    CanClaim(w, capabilities) && (w.Destination is null || w.Destination == capabilities.Destination),
                    1, w.WorkerEnqueuedAt));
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
