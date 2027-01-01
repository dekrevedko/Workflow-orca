using System.Globalization;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Abstractions.Providers;

// Append authorizes one workflow stream. Snapshot every target collection before
// waiting for a lock so validation and mutation cannot enumerate different rows.
internal static class WorkflowWriteSet
{
    internal static DurableSubscription? Detach(DurableSubscription? interest) =>
        interest is null ? null : interest with { Members = interest.Members.ToArray() };

    internal static global::OrcaCore.Abstractions.Durable.WorkflowEvent DetachEvent(
        global::OrcaCore.Abstractions.Durable.WorkflowEvent item) => item switch
    {
        WorkflowWaitMatchedEvent matched => matched with { Payload = matched.Payload?.ToArray() },
        WorkflowWaitRegisteredEvent registered => registered with { Subscription = Detach(registered.Subscription) },
        _ => item
    };

    internal static ProviderCommitBatch Capture(ProviderCommitBatch source) => source with
    {
        WaitIds = source.WaitIds?.ToArray(),
        Parking = source.Parking is { } parking ? parking with
        {
            Checkpoint = parking.Checkpoint with { Payload = parking.Checkpoint.Payload.ToArray() },
            Attempts = new Dictionary<string, AttemptPosition>(parking.Attempts)
        } : null,
        Events = source.Events.Select(DetachEvent).ToArray(),
        Subscriptions = source.Subscriptions?.Select(s => s with { Members = s.Members.ToArray() }).ToArray(),
        Activation = source.Activation is { } activation
            ? activation with { Readers = activation.Readers.ToArray() } : null,
        InboxOperations = source.InboxOperations.ToArray(),
        InboxRouteMutations = source.InboxRouteMutations.ToArray(),
        InboxTargetPoisonOperations = source.InboxTargetPoisonOperations.ToArray(),
        StartIdempotencyOperations = source.StartIdempotencyOperations.ToArray(),
        TimerSchedules = source.TimerSchedules.ToArray(),
        ProjectionOperations = CaptureProjections(source.ProjectionOperations),
        OutboxRecords = source.OutboxRecords.Select(write => write with { Payload = write.Payload.ToArray() }).ToArray(),
        OwnerCurrentAttempts = source.OwnerCurrentAttempts is { } positions ? new Dictionary<string, AttemptPosition>(positions) : null,
        Checkpoint = source.Checkpoint is not { } checkpoint ? null : checkpoint with
        {
            Payload = checkpoint.Payload.ToArray(),
            RuntimeState = checkpoint.RuntimeState with
            {
                ActiveResourceTickets = checkpoint.RuntimeState.ActiveResourceTickets.ToArray(),
                ActiveTimers = checkpoint.RuntimeState.ActiveTimers.ToArray(),
                ActiveWaits = checkpoint.RuntimeState.ActiveWaits
                    .Select(w => w with { Subscription = Detach(w.Subscription) }).ToArray(),
                PendingResumes = checkpoint.RuntimeState.PendingResumes
                    .Select(p => p with { Payload = p.Payload?.ToArray() }).ToArray()
            }
        }
    };

    internal static ProjectionWrite[] CaptureProjections(IReadOnlyList<ProjectionWrite> operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        return operations.Select(item => item.InstanceSnapshot is { } summary
            ? item with { InstanceSnapshot = summary with { ActiveWaits = summary.ActiveWaits
                .Select(w => w with { Subscription = Detach(w.Subscription) }).ToArray() } }
            : item).ToArray();
    }

    // Standalone projection import has no execution grant. A managed stream
    // must publish its routes and status through the conditional append.
    internal static IEnumerable<Guid> ImportTargets(ProjectionWrite[] operations)
    {
        if (operations.Any(item => item.InstanceSnapshot is { } summary && !item.InstanceId.Equals(summary.InstanceId)))
            throw new InvalidOperationException("Projection target and summary belong to different workflows.");
        return operations.Select(item => item.InstanceId.Value).Distinct().Order();
    }

    internal static void RequireUnmanaged(InstanceAuthority row)
    {
        if (row.Epoch != 0 || row.Purged)
            throw new InvalidOperationException("Managed workflow projections require an authorized workflow append.");
    }

    internal static bool TargetsOnlyStream(ProviderCommitBatch batch)
    {
        var id = batch.StreamId.InstanceId;
        if (batch.InboxOperations.Count > 1 &&
            batch.InboxOperations.Select(item => item.EventId).Distinct().Count() != batch.InboxOperations.Count)
            return false;
        if (batch.WaitContract is { } contract)
        {
            contract.Validate();
            if (!batch.Events.OfType<WorkflowWaitRegisteredEvent>().Any(wait =>
                    contract.Key == string.Create(CultureInfo.InvariantCulture,
                        $"event/{wait.EventContractVersion}/{wait.EventName}")))
                return false;
        }

        return (batch.Checkpoint is null || id.Equals(batch.Checkpoint.InstanceId)) &&
            batch.Events.All(item => id.Equals(item.InstanceId)) &&
            batch.OutboxRecords.All(item =>
                (batch.Activation is null || item.Kind != OutboxKinds.Continue || item.WorkerInstanceId.HasValue) &&
                (batch.Activation is null || item.Kind != OutboxKinds.WorkflowEvent || item.WorkerWriterKey is not null) &&
                (item.WorkerInstanceId is null || (item.WorkerInstanceId == id.Value && item.Kind == OutboxKinds.Continue)) &&
                (item.WorkerWriterKey is null || item.Kind == OutboxKinds.WorkflowEvent)) &&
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
