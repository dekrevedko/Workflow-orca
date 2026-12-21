using System.Security.Cryptography;
using OrcaCore.Abstractions.Durable;

namespace OrcaCore.Abstractions.Providers;

internal static class RecoveryRules
{
    internal const string MaterializationFailed = "workflow-event-materialization-failed";

    internal static void RequireProvider(IWorkflowContractCatalog provider)
    {
        if (provider is not IDeadLetterBackend or not IExternalDispatchGuard or not ISubscriptionInbox)
            throw new NotSupportedException("The provider lacks atomic delivery, recovery or dispatch capabilities.");
    }

    internal static bool CanFail(InboxRecord row) =>
        InboxFailureScope.Current is { } proof
            ? (row.InstanceId is null || row.InstanceId.Value == proof.Target) &&
                proof.Generation == row.Generation && proof.Revision == row.Revision &&
                proof.AcceptanceSequence == row.AcceptanceSequence
            : row.Generation == 0;

    internal static bool CanApply(InboxRecord row, InboxWrite write) =>
        row.State != InboxRecordState.Poisoned && row.Generation == write.Generation &&
        (write.ExpectedDeliveryRevision is null || write.ExpectedDeliveryRevision == row.Revision) &&
        (row.Generation == 0 ||
            write.ExpectedDeliveryRevision == row.Revision &&
            write.ExpectedState == InboxRecordState.Received && write.MatchedWaitId is not null &&
            row.InstanceId?.Equals(write.TargetInstanceId) == true &&
            (row.BindingDigest is not null || row.MatchedWaitId?.Equals(write.MatchedWaitId) == true &&
                row.MatchedWaitSequence == write.MatchedWaitSequence));

    private static bool Current(InstanceAuthority? authority, WorkflowProjectionSnapshot? snapshot,
        Guid target, DateTimeOffset now) =>
        authority is { Terminal: false, Purged: false, PendingFailure: false, CleanupPending: false, Reserved: false,
            PendingConfirmations.Count: 0, Settlements.Count: 0, AwaitingReleaseAt: null,
            Control: InstanceControl.None, Partition: not null } &&
        authority.Instance == target && snapshot?.InstanceId.Value == target &&
        snapshot.Status is WorkflowInstanceStatus.Waiting or WorkflowInstanceStatus.Running &&
        snapshot.ArchivedAt is null && !(authority.WorkflowDeadline <= authority.Observe(now));

    private static bool Exclusive(WorkflowProjectionActiveWaitSnapshot wait, DurableEventEnvelope envelope) =>
        wait.Subscription is null && wait.EventName == envelope.EventName &&
        wait.EventContractVersion == envelope.EventContractVersion && wait.CorrelationId.Equals(envelope.CorrelationId);

    internal static InboxRecord CaptureWait(InboxRecord row, InstanceAuthority? authority,
        WorkflowProjectionSnapshot? snapshot, DateTimeOffset now)
    {
        if (row.MatchedWaitId is not null || row.BindingDigest is not null || row.Envelope is not { } envelope ||
            !CanFail(row) || InboxFailureScope.Current is not { Target: { } target, WaitId: { } waitId,
                WaitSequence: { } sequence } || row.InstanceId is { } original && original.Value != target ||
            !Current(authority, snapshot, target, now) ||
            row.Route?.DefinitionId is { } definition && !definition.Equals(snapshot!.DefinitionId)) return row;

        var wait = snapshot!.ActiveWaits.SingleOrDefault(w => w.WaitId.ToString() == waitId &&
            w.WaitSequence == sequence && Exclusive(w, envelope));
        if (wait is null) return row;
        var grant = authority!.Take(Guid.CreateVersion7(), authority.Partition!, now, InstanceControl.None);
        if (grant is null) return row;
        // The transaction holds the authority until the delivery update and grant release commit together.
        if (!authority.Release(grant, now, false)) throw new InvalidOperationException("Wait evidence lost authority.");
        return row with { InstanceId = snapshot.InstanceId, MatchedWaitId = wait.WaitId, MatchedWaitSequence = sequence };
    }

    internal static bool LostWait(InboxRecord row, WorkflowProjectionSnapshot snapshot) =>
        row.Generation > 0 && row.State == InboxRecordState.Received && row.BindingDigest is null &&
        !snapshot.ActiveWaits.Any(w => w.WaitId.Equals(row.MatchedWaitId) && w.WaitSequence == row.MatchedWaitSequence &&
            row.Envelope is { } envelope && Exclusive(w, envelope));

    internal static RepairDecision Inbox(RecoveryRequest request, FailureEpisode episode, InboxRecord? row,
        InstanceAuthority? authority, WorkflowProjectionSnapshot? snapshot, DurableSubscription? subscription,
        int pending, DateTimeOffset now, out InboxRecord? scheduled, DateTimeOffset? waitDeadline = null)
    {
        scheduled = null;
        if (row is not { State: InboxRecordState.Poisoned } || row.Generation != episode.Generation ||
            row.Revision != episode.DeliveryRevision || row.InstanceId?.Value != episode.Target ||
            row.AcceptanceSequence != episode.Order || row.EventId.Value != episode.EventId ||
            row.EnvelopeFingerprint != episode.Fingerprint) return RepairDecision.Conflict;

        if (!request.Redrive) return RepairDecision.Applied;
        if (episode.ClosureOnly || episode.Target is not { } target || row.Envelope is not { } envelope ||
            row.Route?.Kind != episode.Route || row.BindingDigest != episode.Binding ||
            !Current(authority, snapshot, target, now) || authority!.Store != request.Scope ||
            envelope.PayloadSchemaDigest is null || envelope.PayloadSchemaDigest != episode.Schema ||
            envelope.EventId.Value != episode.EventId || envelope.EventName != episode.Contract ||
            envelope.EventContractVersion != episode.Version || envelope.CorrelationId.Value != episode.Correlation ||
            envelope.CausationEventId?.Value != episode.Cause ||
            !MatchesFingerprint(row, envelope)) return RepairDecision.Ineligible;

        if (row.BindingDigest is { } binding)
        {
            if (row.Route?.Kind != InboxRouteKinds.SubscriptionTarget || subscription is null ||
                binding != subscription.BindingDigest || row.Route.EventName.Value != subscription.Name ||
                !subscription.Matches(envelope)) return RepairDecision.Ineligible;
            if (pending >= 1024) return RepairDecision.Full;
        }
        else if (waitDeadline <= authority.Floor || row.MatchedWaitId is null || row.MatchedWaitId.ToString() != episode.WaitId ||
                 row.MatchedWaitSequence != episode.WaitSequence ||
                 !snapshot!.ActiveWaits.Any(w => w.WaitId.Equals(row.MatchedWaitId) &&
                    w.WaitSequence == row.MatchedWaitSequence && Exclusive(w, envelope))) return RepairDecision.Ineligible;

        var grant = authority.Take(Guid.CreateVersion7(), authority.Partition!, now, InstanceControl.None);
        if (grant is null) return RepairDecision.Busy;
        if (!authority.Release(grant, now, true)) throw new InvalidOperationException("Repair lost its instance fence.");
        scheduled = row with
        {
            State = InboxRecordState.Received, Revision = checked(row.Revision + 1), Generation = checked(row.Generation + 1),
            PoisonCode = null, PoisonDetail = null, FirstFailureAt = null, LastFailureAt = null,
            HandoffFailureCount = 0, HandoffRetryNotBefore = null
        };
        return RepairDecision.Applied;
    }

    private static bool MatchesFingerprint(InboxRecord row, DurableEventEnvelope envelope)
    {
        try { return row.EnvelopeFingerprint == DurableEventEnvelopeFingerprint.Create(envelope); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    internal static RepairDecision Outbox(RecoveryRequest request, FailureEpisode episode, OutboxWrite? write,
        OutboxRecordState state, DateTimeOffset now, out OutboxWrite? scheduled)
    {
        scheduled = null;
        if (write is null || state != OutboxRecordState.Poisoned || write.Kind != OutboxKinds.WorkflowEvent ||
            write.OutboxRecordId.Value != episode.Publication || write.Generation != episode.Generation ||
            write.DispatchAttempt != episode.DeliveryRevision) return RepairDecision.Conflict;
        if (!request.Redrive) return RepairDecision.Applied;
        if (episode.ClosureOnly || write.Destination is null || write.Destination != episode.Destination ||
            write.EventIdentity != episode.EventId || write.EventVersion != episode.Version ||
            write.FailureLimit <= 0 || write.FailureLimit != episode.Limit || write.WorkerWriterKey != episode.Binding ||
            write.ContentDigest != episode.Fingerprint || !Intact(write)) return RepairDecision.Ineligible;
        var evidence = request.Evidence;
        if (write.MayHaveSent && (evidence is null || evidence.EpisodeId != episode.Id ||
                evidence.Destination != write.Destination || string.IsNullOrWhiteSpace(evidence.Reference) ||
                evidence.Reference.Length > 256 || evidence.ValidUntil <= now ||
                !(evidence.DeduplicatesDelayedSends || evidence.PriorSendersFenced && evidence.NoPriorEffect)))
            return RepairDecision.Unsafe;
        scheduled = write with
        {
            Generation = checked(write.Generation + 1), FailureCount = 0,
            FirstFailureAt = null, LastFailureAt = null, RetryNotBefore = null,
            ReconciledThroughAttempt = write.MayHaveSent && !evidence!.DeduplicatesDelayedSends
                ? write.DispatchAttempt : null,
            SafetyReference = write.MayHaveSent ? evidence!.Reference : null,
            SafetyUntil = write.MayHaveSent ? evidence!.ValidUntil : null
        };
        return RepairDecision.Applied;
    }

    private static bool Intact(OutboxWrite write) => write.ContentDigest ==
        Convert.ToHexStringLower(SHA256.HashData(write.Payload));

    internal static bool CanSettle(OutboxWrite write) =>
        write.Generation == 0 || WorkerSettlement.Current is { } grant && write.Destination == grant.Destination &&
            write.WorkerWriterKey is { } key && grant.Writers.Contains(key);

    internal static bool CanClaim(OutboxWrite write, WorkerCapabilities? capabilities, DateTimeOffset now) =>
        write.Kind != OutboxKinds.WorkflowEvent || !(write.RetryNotBefore > now) &&
            (write.Destination is null || write.Destination == capabilities?.Destination);

    internal static string? SendRefusal(OutboxWrite write, string? destination, DateTimeOffset now)
    {
        if (write.Kind != OutboxKinds.WorkflowEvent) return "not-external";
        if (write.Destination is not null && write.Destination != destination) return "changed-destination";
        if (write.ContentDigest is not null && !Intact(write)) return "invalid-publication";
        if (write.Generation == 0) return null;
        if (write.Destination is null || write.ContentDigest is null || write.EventIdentity is null ||
            write.WorkerWriterKey is null) return "missing-publication-proof";
        if (write.MayHaveSent && (write.EnteredAttempt > write.ReconciledThroughAttempt || write.SafetyUntil is null || write.SafetyUntil <= now ||
            string.IsNullOrWhiteSpace(write.SafetyReference))) return "resend-not-safe";
        return null;
    }

    internal static OutboxWrite Failure(OutboxWrite write, DateTimeOffset now, bool permanent, out bool poison)
    {
        var count = checked(write.FailureCount + 1);
        poison = permanent || count >= write.FailureLimit;
        return write with
        {
            FailureCount = count, FirstFailureAt = write.FirstFailureAt ?? now, LastFailureAt = now,
            RetryNotBefore = poison || write.EventIdentity is null ? null :
                now.AddSeconds(Math.Min(60, 1 << Math.Min(6, count - 1)))
        };
    }
}
