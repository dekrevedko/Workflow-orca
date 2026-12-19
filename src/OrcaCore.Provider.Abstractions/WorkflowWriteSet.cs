using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Abstractions.Providers;

// Append authorizes one workflow stream. Snapshot every target collection before
// waiting for a lock so validation and mutation cannot enumerate different rows.
internal static class WorkflowWriteSet
{
    internal static ProviderCommitBatch Capture(ProviderCommitBatch source) => source with
    {
        Events = source.Events.ToArray(),
        InboxOperations = source.InboxOperations.ToArray(),
        InboxRouteMutations = source.InboxRouteMutations.ToArray(),
        InboxTargetPoisonOperations = source.InboxTargetPoisonOperations.ToArray(),
        StartIdempotencyOperations = source.StartIdempotencyOperations.ToArray(),
        TimerSchedules = source.TimerSchedules.ToArray(),
        ProjectionOperations = source.ProjectionOperations.ToArray(),
        OutboxRecords = source.OutboxRecords.Select(write => write with { Payload = write.Payload.ToArray() }).ToArray(),
        OwnerCurrentAttempts = source.OwnerCurrentAttempts is { } positions ? new Dictionary<string, AttemptPosition>(positions) : null,
        Checkpoint = source.Checkpoint is not { } checkpoint ? null : checkpoint with
        {
            Payload = checkpoint.Payload.ToArray(),
            RuntimeState = checkpoint.RuntimeState with
            {
                ActiveResourceTickets = checkpoint.RuntimeState.ActiveResourceTickets.ToArray(),
                ActiveTimers = checkpoint.RuntimeState.ActiveTimers.ToArray(),
                ActiveWaits = checkpoint.RuntimeState.ActiveWaits.ToArray(),
                PendingResumes = checkpoint.RuntimeState.PendingResumes.ToArray()
            }
        }
    };

    internal static bool TargetsOnlyStream(ProviderCommitBatch batch)
    {
        var id = batch.StreamId.InstanceId;
        return (batch.Checkpoint is null || id.Equals(batch.Checkpoint.InstanceId)) &&
            batch.Events.All(item => id.Equals(item.InstanceId)) &&
            batch.InboxOperations.All(item =>
                (item.TargetInstanceId is null || id.Equals(item.TargetInstanceId)) &&
                (item.Envelope?.Route.InstanceId is not { } target || id.Equals(target))) &&
            batch.InboxRouteMutations.All(item => item.Route.InstanceId is null || id.Equals(item.Route.InstanceId)) &&
            batch.InboxTargetPoisonOperations.All(item => id.Equals(item.InstanceId)) &&
            batch.StartIdempotencyOperations.All(item => id.Equals(item.InstanceId)) &&
            batch.TimerSchedules.All(item => id.Equals(item.InstanceId)) &&
            batch.ProjectionOperations.All(item => id.Equals(item.InstanceId) &&
                (item.InstanceSnapshot is null || id.Equals(item.InstanceSnapshot.InstanceId)));
    }

    // A state-only transition can name just the event. Conversely an accepted
    // correlation record has no instance until a matching owner targets itself.
    internal static bool OwnsInboxRecord(InstanceId instance, InboxWrite operation, InboxRecord existing) =>
        existing.InstanceId is { } owner ? instance.Equals(owner) : instance.Equals(operation.TargetInstanceId);
}
