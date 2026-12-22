using System.Diagnostics;
using System.Runtime.CompilerServices;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.Abstractions.Serialization;

namespace OrcaCore.Providers.InMemory;

internal sealed record DagChildFactImage(string Type, string Payload);
internal sealed record DagChildImage(Guid Id, DagChildFactImage[] Events, CheckpointWrite? Checkpoint,
    WorkflowProjectionSnapshot? Summary, InstanceAuthority? Authority);

// The store's route converter uses a private persistence DTO. Keep all six route fields in
// the source-generated image without requiring reflection-based metadata for that DTO.
internal sealed record DagRouteImage(string Kind, InstanceId? Instance, DefinitionId? Definition,
    EventName Name, EventContractVersion Version, CorrelationId Correlation)
{
    internal static DagRouteImage Capture(InboxRouteKey route) => new(route.Kind, route.InstanceId,
        route.DefinitionId, route.EventName, route.EventContractVersion, route.CorrelationId);
}

internal sealed record DagInboxImage(InboxRecord Record, DagRouteImage? Route)
{
    internal static DagInboxImage Capture(InboxRecord row) => new(row with { Route = null },
        row.Route is { } route ? DagRouteImage.Capture(route) : null);
}

internal sealed record DagRepairInventory(long CreationSequence, long LeaseSequence, Guid? ObserverCursor,
    DagChildImage[] Children, KeyValuePair<string, string>[] Contracts, SubscriptionRegistration[] Subscriptions,
    long AcceptanceSequence, DagInboxImage[] Inbox, KeyValuePair<DagRouteImage, long>[] Routes,
    StoredTimerSchedule[] Timers, OutboxWrite[] Dispatched, ProjectionWrite[] Projections, RecoveryLedger Recovery);

internal enum DagRepairFault { None, BeforeSwap, AfterSwap, AfterCommit }

internal sealed partial class InMemoryWorkflowProvider
{
    private readonly List<OutboxWrite> dispatched = [];
    private long remainingDispatchBytes = DagRunHistoryVerifier.MaximumHistoryBytes;
    private bool dispatchEvidenceIncomplete;

    partial void RecordDispatchEvidence(OutboxWrite record)
    {
        lock (gate)
        {
            if (dispatchEvidenceIncomplete) return;

            // A lower bound on the serialized image. Its exact size is checked at verification.
            // Once the append-only inventory cannot fit, no later capture can certify its prefix.
            var bytes = 4L * ((record.Payload.LongLength + 2) / 3) + (record.Kind?.Length ?? 0);
            if (dispatched.Count >= DagRunHistoryVerifier.MaximumEvents || bytes > remainingDispatchBytes)
            {
                dispatchEvidenceIncomplete = true;
                return;
            }
            dispatched.Add(CloneOutboxWrite(record));
            remainingDispatchBytes -= bytes;
        }
    }

    // Retry knowledge belongs to this in-process exercise, never to the run or a provider receipt.
    // An unrelated stale plan must not be accepted just because the projection is now healthy.
    private sealed record AppliedDagPlan(string Before, string After);
    private readonly ConditionalWeakTable<DagVerificationImage, AppliedDagPlan> appliedDagPlans = new();

    // Development-only fault points. An observer can be released while the store gate is held.
    internal DagRepairFault DagRepairFailure { get; init; }
    internal (ManualResetEventSlim Arrived, ManualResetEventSlim Resume)? DagRepairPause { get; init; }

    internal DagVerificationReport ApplyDagRepair(Guid runId, DagVerificationImage? image, string? plan,
        bool writersAndDeliveryStopped, bool projectionDamageOnly)
    {
        if (!writersAndDeliveryStopped || !projectionDamageOnly)
            return new(runId, DagVerificationStatus.ConflictingEvidence, "isolation-required");
        if (image is null || !DagRunStoreRules.LowerHash(plan))
            return new(runId, DagVerificationStatus.ConflictingEvidence, "missing-image-or-plan");
        return InspectDagHistory(runId, image, out _, plan);
    }

    // Called only under the workflow gate. The image is serialized before the lock is released,
    // including byte contents and dispositions, never saved as references into live provider state.
    private DagRepairInventory? CaptureDagInventory(DagRunSnapshotV1 run, long started,
        out Dictionary<Guid, DagChildEvidence> children, out HashSet<Guid> coordinates)
    {
        children = [];
        coordinates = [];
        const int limit = DagRunHistoryVerifier.MaximumEvents;
        var registrations = subscriptions.Capture();
        if (streams.Count > limit || registrations.Length > limit || timers.Count > limit || authorities.Count > limit ||
            summaries.Count > limit || checkpoints.Count > limit || dispatched.Count > limit || projections.Count > limit ||
            contracts.Count > limit || inbox.Count > limit || definitionFanoutTargets.Count > limit ||
            inboxRouteRevisions.Count > limit ||
            recovery.Episodes.Count > limit || recovery.Audit.Count > limit || recovery.Receipts.Count > limit ||
            startIdempotency.Count > limit || startIntents.Count > limit) return null;

        var images = new List<DagChildImage>();
        var count = 0;
        long bytes = 0;
        foreach (var node in run.Nodes)
        {
            if (Stopwatch.GetElapsedTime(started) >= DagVerificationTimeout) return null;
            var id = DagRunStateReducer.ChildId(run.RunId, node.Ordinal);
            if (!coordinates.Add(id) || dagRuns.ContainsKey(id)) return null;
            var instance = InstanceId.Parse(id.ToString("D"));
            var events = streams.GetValueOrDefault(new WorkflowStreamId(instance));
            var checkpoint = checkpoints.GetValueOrDefault(instance);
            var summary = summaries.GetValueOrDefault(instance);
            var authority = authorities.GetValueOrDefault(id);
            if (events is null && checkpoint is null && summary is null && authority is null) continue;
            children.Add(id, new(events ?? [], checkpoint));
            if (events is not null && (count += events.Count) > limit) return null;
            bytes += checkpoint?.Payload.LongLength ?? 0;
            var facts = new List<DagChildFactImage>();
            if (events is not null)
            {
                foreach (var fact in events)
                {
                    var payload = WorkflowEventCodec.Serialize(fact);
                    bytes += payload.Length;
                    if (bytes > DagRunHistoryVerifier.MaximumHistoryBytes ||
                        Stopwatch.GetElapsedTime(started) >= DagVerificationTimeout) return null;
                    facts.Add(new(WorkflowEventCodec.ToEventType(fact), payload));
                }
            }
            images.Add(new(id, facts.ToArray(), checkpoint, summary, authority));
        }

        // Inspect all existing child keys, including other runs' index claims and unrelated
        // workflow starts. An unbound child key is never adopted as the repaired run's child.
        var keys = coordinates;
        foreach (var (id, other) in dagRuns)
        {
            if (id == run.RunId) continue;
            if ((count += other.Snapshot.Nodes.Count) > limit ||
                other.Snapshot.Nodes.Any(n => n.ChildInstanceId is { } c && keys.Contains(c.Value))) return null;
        }
        if (bytes > DagRunHistoryVerifier.MaximumHistoryBytes ||
            summaries.Values.Any(s => s.ParentInstanceId?.Value == run.RunId && !keys.Contains(s.InstanceId.Value)) ||
            checkpoints.Values.Any(c => c.ParentInstanceId?.Value == run.RunId && !keys.Contains(c.InstanceId.Value)) ||
            startIdempotency.Values.Any(r => keys.Contains(r.InstanceId.Value)) ||
            startIntents.Values.Any(r => r.InstanceId is { } c && keys.Contains(c.Value))) return null;

        return new(dagCreationSequence, dagLeaseSequence, lastDagObserverScanned, images.ToArray(),
            contracts.OrderBy(p => p.Key, StringComparer.Ordinal).ToArray(),
            registrations.Where(s => keys.Contains(s.Instance.Value)).OrderBy(s => s.Instance.Value).ToArray(),
            nextInboxAcceptanceSequence,
            inbox.Values.Concat(definitionFanoutTargets.Values)
                .Where(i => i.InstanceId is { } c && keys.Contains(c.Value)).OrderBy(i => i.AcceptanceSequence)
                .Select(DagInboxImage.Capture).ToArray(),
            inboxRouteRevisions.Select(r => KeyValuePair.Create(DagRouteImage.Capture(r.Key), r.Value)).ToArray(),
            timers.Values.Where(t => keys.Contains(t.Request.InstanceId.Value)).OrderBy(t => t.Request.TimerId.Value).ToArray(),
            dispatched.ToArray(), projections.Where(p => keys.Contains(p.InstanceId.Value)).ToArray(), recovery);
    }

    private DagVerificationReport ApplyDagRepairLocked(DagRunStoredState original, DagRunHistoryVerifier fold,
        DagLiveEvidence live, Dictionary<Guid, DagChildEvidence> children, DagVerificationReport observed,
        DagVerificationImage image, string plan, long started)
    {
        var id = observed.RunId;
        DagVerificationReport Conflict(string reason) =>
            new(id, DagVerificationStatus.ConflictingEvidence, reason, observed.Version);
        if (!Quiescent(original, live, children)) return Conflict("owner-or-operation-conflict");
        var duties = live.Outbox.Where(p => p.Value.Write.DagRunOwner == id)
            .Select(p => new DagDuty(p.Key.Value, p.Value.Write.Kind, p.Value.InstanceId.Value,
                p.Value.Write.Payload, p.Value.State.ToString(), p.Value.Write.RecipientHostId,
                p.Value.Write.DagRunSubscriptionId)).ToArray();
        if (!DagRunRepairRules.Consistent(fold.Snapshot, duties, children))
            return Conflict("child-or-delivery-conflict");
        if (Stopwatch.GetElapsedTime(started) >= DagVerificationTimeout) return Conflict("verification-timeout");

        if (observed.Status == DagVerificationStatus.Verified)
        {
            if (plan == observed.Plan || appliedDagPlans.TryGetValue(image, out var saved) &&
                saved.Before == plan && saved.After == observed.Plan) return observed with { Reason = "unchanged" };
            return Conflict("stale-plan");
        }
        if (observed.Status != DagVerificationStatus.ProjectionMismatch || observed.Plan != plan)
            return Conflict("stale-plan");

        // Construct both replacement values detached. No append, claim, lease, notification
        // or subscription path participates in this operation.
        var candidate = DagRunStoreRules.CopyForWrite(original);
        candidate.Snapshot = original.Snapshot with { Nodes = fold.Snapshot.Nodes };
        candidate.Checkpoint = original.Checkpoint with { Payload = fold.CheckpointBytes };
        _ = DagRunStoreRules.ReadCheckpoint(candidate.Checkpoint);
        if (!DagRunStoreRules.CheckpointBytes(candidate.Snapshot).AsSpan().SequenceEqual(candidate.Checkpoint.Payload))
            return Conflict("candidate-mismatch");
        if (Stopwatch.GetElapsedTime(started) >= DagVerificationTimeout) return Conflict("verification-timeout");
        if (DagRepairFailure == DagRepairFault.BeforeSwap) throw new IOException("Interrupted before DAG swap.");

        var committed = false;
        DagVerificationReport verified;
        try
        {
            dagRuns[id] = candidate;
            if (DagRepairPause is { } pause)
            {
                pause.Arrived.Set();
                var remaining = DagVerificationTimeout - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero || !pause.Resume.Wait(remaining)) return Conflict("verification-timeout");
            }
            if (DagRepairFailure == DagRepairFault.AfterSwap) throw new IOException("Interrupted during DAG swap.");
            verified = InspectDagHistoryLocked(id, image, started, out _);
            if (verified.Status != DagVerificationStatus.Verified) return Conflict("readback-failed");
            appliedDagPlans.AddOrUpdate(image, new(plan, verified.Plan!));
            committed = true;
        }
        finally
        {
            if (!committed) dagRuns[id] = original;
        }
        if (DagRepairFailure == DagRepairFault.AfterCommit) throw new IOException("DAG commit reply lost.");
        return verified with { Reason = "repaired" };
    }

    private bool Quiescent(DagRunStoredState run, DagLiveEvidence live,
        IReadOnlyDictionary<Guid, DagChildEvidence> children)
    {
        if (run.NewOutbox.Count != 0 || run.CreationSequence > dagCreationSequence ||
            dagRuns.Values.Any(r => r.ActiveRequest is not null) ||
            outbox.Values.Any(p => p.State == OutboxRecordState.Claimed || p.ClaimedUntil is not null) ||
            timers.Values.Any(t => t.ClaimedUntil is not null) ||
            authorities.Values.Any(a => a.Current is not null || a.Activity.Values.Any(d => d.Returned is null)) ||
            run.Observers.Any(p => p.Key == Guid.Empty || p.Key != p.Value.Subscription.SubscriptionId ||
                p.Value.Subscription.RecipientHostId == Guid.Empty || p.Value.Subscription.RunId != run.Snapshot.RunId ||
                p.Value.Subscription.AfterVersion.Value > run.Snapshot.StreamVersion.Value) ||
            live.Outbox.Any(p => p.Key != p.Value.Write.OutboxRecordId ||
                p.Value.Write.DagRunOwner != live.Header.RunId &&
                (p.Value.Write.DagRunOwner is not null || !children.ContainsKey(p.Value.InstanceId.Value))) ||
            !ConsistentTurns(run)) return false;
        foreach (var child in live.Inventory.Children)
        {
            var facts = children[child.Id].Events;
            var terminal = facts.LastOrDefault() as WorkflowTerminalEvent;
            // Independent resource-governance stores have their own lock domains. Do not
            // infer protected settlement or ownership from a DAG or workflow checkpoint.
            if (child.Authority is not { } authority || authority.Instance != child.Id ||
                authority.Store != live.Store || authority.Purged || authority.Terminal != (terminal is not null) ||
                authority.Reserved || authority.CleanupPending || authority.ProtectedHead is not null ||
                authority.EvidenceCheckAt is not null || authority.AwaitingReleaseAt is not null ||
                authority.PendingConfirmations.Count != 0 ||
                authority.Settlements.Count != 0 ||
                child.Checkpoint?.RuntimeState.ActiveResourceTickets.Count > 0 ||
                facts.FirstOrDefault() is not WorkflowStartedEvent start ||
                child.Summary is not { } summary || summary.InstanceId.Value != child.Id ||
                summary.DefinitionId != start.DefinitionId || summary.DefinitionVersion != start.DefinitionVersion ||
                summary.StreamVersion != child.Events.Length || terminal is not null && summary.Status != terminal.Status ||
                summary.ParentInstanceId?.Value != live.Header.RunId || summary.RootInstanceId?.Value != live.Header.RunId)
                return false;
        }
        return true;
    }

    private bool ConsistentTurns(DagRunStoredState run)
    {
        var grants = new HashSet<long>();
        var queue = new HashSet<long>();
        var committed = 0;
        foreach (var (key, turn) in run.Requests)
        {
            if (key == Guid.Empty || key != turn.RequestId || turn.OwnerId == Guid.Empty ||
                turn.QueueSequence < 1 || turn.QueueSequence > dagLeaseSequence || !queue.Add(turn.QueueSequence) ||
                turn.State is not (DagRunStoreRules.Waiting or DagRunStoreRules.Consumed) ||
                turn.ExpiresAt is not null) return false;
            if (turn.GrantedToken is { } token)
            {
                if (turn.State != DagRunStoreRules.Consumed || token < 1 || token > run.Fence || !grants.Add(token) ||
                    turn.GrantedAt is null || turn.HardDeadline is null) return false;
                if (turn.AppendCommitted) committed++;
            }
            else if (turn.AppendCommitted || turn.GrantedAt is not null || turn.HardDeadline is not null) return false;
        }
        // Creation is the only operation without a grant. A grouped terminal is still one append.
        return grants.Count == run.Fence && committed == run.Operations.Count - 1;
    }
}
