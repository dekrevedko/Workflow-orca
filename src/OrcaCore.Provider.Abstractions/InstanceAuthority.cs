using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Primitives;
using System.Text.Json.Serialization;

namespace OrcaCore.Abstractions.Providers;

internal enum InstanceControl { None, Cancellation, Termination, Deadline }

internal sealed record ExecutionGrant(Guid Store, Guid Instance, Guid Boot, long Epoch, long Revision,
    long ControlRevision, InstanceControl Control)
{
    internal bool StopElected { get; init; }
}

internal sealed record PhysicalDispatch(Guid Id, ExecutionGrant Grant, long Generation, string Operation,
    int Attempt, bool Protected, DateTimeOffset? Deadline = null)
{
    public Guid? EvidenceCorrelation { get; init; }
}

internal sealed record AttemptPosition(long Generation, int Ordinal, DateTimeOffset? Deadline)
{
    // Null has no positive proof. Only the admission checkpoint installs false.
    public bool? DispatchAdmitted { get; init; }
    public PhysicalDispatch? LastProtectedDispatch { get; init; }
    public bool AwaitingRetry { get; init; }
}
internal sealed record SettlementCheck(DateTimeOffset Due, long Revision, string? Reason, Guid Store = default);
// Persist the checkpoint binding independently of the workflow payload. A partial
// restore cannot turn deleted evidence or altered pending work into a clean exit.
internal sealed record ProtectedPosition(long Version, string Digest)
{
    internal static ProtectedPosition From(CheckpointWrite checkpoint) => new(checkpoint.StreamVersion.Value,
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(checkpoint.Payload)));

    internal bool Matches(CheckpointWrite candidate) =>
        candidate.StreamVersion.Value == Version && From(candidate) == this;
}
internal sealed record SettlementAudit(Guid Intent, Guid Actor, DateTimeOffset At, long From, long To,
    string Reason, string Outcome);

internal sealed record DispatchDecision(PhysicalDispatch Dispatch, bool Timeout);

internal sealed record ActivityEvidence(PhysicalDispatch Dispatch, DateTimeOffset Until,
    DateTimeOffset? Returned = null, bool Residual = false, DateTimeOffset? AdmittedAt = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrdinaryReceipt? Ordinary { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FrozenUntil { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OrdinaryExpired { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EntryConfirmed { get; init; }
    internal DateTimeOffset OrdinaryUntil => FrozenUntil is { } frozen && frozen < Until ? frozen : Until;
}

internal interface IInstanceAuthorityStore
{
    ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token);
    ValueTask<T> UpdateAuthorityAsync<T>(Guid instance, Func<InstanceAuthority, DateTimeOffset, T> apply,
        CancellationToken token);
    ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null);
}

// All operations run under the provider lock for (store, workflow stream).
// A grant is a capability for one activation. A dispatch receipt is evidence only.
internal sealed partial class InstanceAuthority
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    public Guid Store { get; set; }
    public Guid Instance { get; set; }
    public string? Partition { get; set; }
    public WorkerActivation? Activation { get; set; }
    public long Epoch { get; set; }
    public long ControlRevision { get; set; }
    public DateTimeOffset? AcknowledgeBy { get; set; }
    public ExecutionGrant? Current { get; set; }
    public DateTimeOffset Until { get; set; }
    public DateTimeOffset Floor { get; set; }
    public DateTimeOffset? RecoverAt { get; set; }
    public bool DrivePending { get; set; }
    public DateTimeOffset? WorkflowDeadline { get; set; }

    // Deadline escalation can preempt an unexpired owner. Keep a separate wake even
    // after a clean release, without mistaking a future deadline for a pending drive.
    internal DateTimeOffset? NextRecoveryAt
    {
        get
        {
            if (Purged) return null;
            if (Current is null && EvidenceCheckAt is not null) return EvidenceCheckAt;
            // No final publication is possible until every duty is ready.
            // One blocked writer must not leave a second, already-verified
            // sibling permanently due in the recovery index.
            if (Current is null && (ElectedStop is not null || PendingFailure) && Settlements.Count > 0)
                return Settlements.Values.Max(check => check.Due);
            var wake = RecoverAt;
            void Include(DateTimeOffset? next)
            {
                if (next is not null && (wake is null || next < wake)) wake = next;
            }
            if (!Terminal && !PendingFailure && ElectedStop is null && Control != InstanceControl.Deadline) Include(WorkflowDeadline);
            // The active turn owns the next read until its admission expires.
            if (Current is null)
            {
                if (PendingConfirmations.Count != 0) Include(Floor.AddSeconds(1));
                Include(AwaitingReleaseAt);
                if (OrdinaryWaits is not null)
                    foreach (var wait in OrdinaryWaits.Values) Include(wait.Due);
                foreach (var check in Settlements.Values) Include(check.Due);
            }
            return wake;
        }
    }

    public InstanceControl Control { get; set; }
    public Dictionary<string, AttemptPosition>? Attempts { get; set; }
    public Dictionary<Guid, ActivityEvidence> Activity { get; set; } = [];
    public bool Terminal { get; set; }
    public bool PendingFailure { get; set; }
    public InstanceControl? ElectedStop { get; set; }
    public bool CleanupPending { get; set; }
    public ProtectedPosition? ProtectedHead { get; set; }
    public DateTimeOffset? EvidenceCheckAt { get; set; }
    // Written in the accepting governance transaction, independently of the
    // governance snapshot. Retained across tombstone repair and store rotation.
    public Dictionary<string, string> DispositionReceipts { get; set; } = [];
    public HashSet<string> PendingConfirmations { get; set; } = [];
    public Dictionary<Guid, SettlementCheck> Settlements { get; set; } = [];
    public List<SettlementAudit> SettlementHistory { get; set; } = [];
    public DateTimeOffset? AwaitingReleaseAt { get; set; }
    public bool Purged { get; set; }
    public bool Reserved { get; set; }

    internal bool CanMaintain(DateTimeOffset now) => !Purged && !CleanupPending && !Reserved &&
        PendingConfirmations.Count == 0 && Settlements.Count == 0 && AwaitingReleaseAt is null &&
        (Current is null || Until <= Observe(now)) && Control == InstanceControl.None &&
        (Epoch == 0 || Terminal) && !IsActive(now);

    internal void Retire()
    {
        Purged = true;
        Activation = null;
        Current = null;
        RecoverAt = null;
    }

    internal DateTimeOffset Observe(DateTimeOffset now) => Floor = now > Floor ? now : Floor;

    internal ExecutionGrant? Take(Guid boot, string partition, DateTimeOffset now, InstanceControl request, bool driving = false)
    {
        if (Partition is not null && !string.Equals(Partition, partition, StringComparison.Ordinal))
            throw new InvalidOperationException("The workflow belongs to another governance partition.");
        if (Purged) return null;
        now = Observe(now);
        if (WorkflowDeadline <= now) request = InstanceControl.Deadline;
        var escalate = !Terminal && !PendingFailure && ElectedStop is null && request > Control;
        if (Current is not null && now < Until && !escalate && !(AcknowledgeBy <= now)) return null;
        if (escalate)
        {
            ControlRevision = checked(ControlRevision + 1);
            Control = request;
            RemoveOrdinaryWaits(null);
        }
        // Only a driver taking responsibility for a fresh read may consume this wake.
        // A cold promotion may race its last empty read. A callback or maintenance
        // command borrowing the key must also preserve an expired owner's duty.
        DrivePending = !driving && !Terminal && (DrivePending || RecoverAt is not null || Current is not null);
        Partition ??= partition;
        Epoch = checked(Epoch + 1);
        Until = now + Window;
        if (escalate || AcknowledgeBy is not null) AcknowledgeBy = now.AddSeconds(5);
        RecoverAt = AcknowledgeBy ?? Until;
        return Current = new(Store, Instance, boot, Epoch, 1, ControlRevision, Control)
            { StopElected = ElectedStop is not null };
    }

    internal bool Owns(ExecutionGrant grant, DateTimeOffset now) =>
        grant.Store == Store && grant.Instance == Instance &&
        Observe(now) < Until && !(AcknowledgeBy <= Floor) && Current is { } live && live.Store == grant.Store &&
        live.Instance == grant.Instance && live.Boot == grant.Boot && live.Epoch == grant.Epoch &&
        grant.ControlRevision == ControlRevision;

    internal ExecutionGrant? Renew(ExecutionGrant grant, DateTimeOffset now)
    {
        if (!Owns(grant, now) || Current != grant) return null;
        Until = Floor + Window;
        RecoverAt = AcknowledgeBy ?? Until;
        return Current = grant with { Revision = checked(grant.Revision + 1) };
    }

    internal bool Release(ExecutionGrant grant, DateTimeOffset now, bool retry)
    {
        if (!Owns(grant, now) || Current != grant) return false;
        Current = null;
        if (AwaitingReleaseAt <= Floor) AwaitingReleaseAt = Floor.AddSeconds(5);
        // An elected final result owns only its scheduled repair wakes. A stale
        // delivery or periodic cancellation pass must not reset their backoff.
        RecoverAt = Settlements.Count != 0 && (PendingFailure || ElectedStop is not null) ? null :
            DrivePending && !Terminal ? Floor :
            CleanupPending || !Terminal && (retry || Control != InstanceControl.None) ? Floor.AddSeconds(1) : null;
        return true;
    }

    // Expiry and resource fencing cannot exclude a body on a muted worker. A
    // missing activity row cannot turn an admitted dispatch back into non-entry.
    private bool ExcludesProtectedBody(string operation, AttemptPosition position)
    {
        if (Activity.Values.Any(row => row.Dispatch.Operation == operation && row.Returned is null))
            return false;
        if (position.DispatchAdmitted == false)
            return position.LastProtectedDispatch is null &&
                !Activity.Values.Any(row => row.Dispatch.Operation == operation &&
                    row.Dispatch.Generation == position.Generation && row.Dispatch.Attempt == position.Ordinal);
        // The provider has validated the current store incarnation of this authority.
        // A reconciled restore retains BOTH historical coordinates under the original
        // store. RecordReturn still admits only mutations from this incarnation.
        return position.DispatchAdmitted == true && position.LastProtectedDispatch is { } prior &&
            prior.Grant.Store != Guid.Empty && prior.Grant.Instance == Instance &&
            (prior.Grant.Store == Store || prior.Grant.Epoch < Epoch) &&
            prior.Protected && prior.Operation == operation && prior.Generation == position.Generation &&
            prior.Attempt == position.Ordinal && prior.Deadline == position.Deadline &&
            Activity.TryGetValue(prior.Id, out var activity) && activity.Dispatch == prior && activity.Returned <= Floor;
    }

    internal bool CanAdmitProtectedAttempt(string operation, long generation, int ordinal)
    {
        if (ordinal == 1)
            return Attempts?.ContainsKey(operation) != true &&
                !Activity.Values.Any(row => row.Dispatch.Operation == operation);
        return Attempts?.GetValueOrDefault(operation) is { } prior && prior.Generation == generation &&
            prior.Ordinal == ordinal - 1 && ExcludesProtectedBody(operation, prior);
    }

    internal bool Admit(PhysicalDispatch dispatch, DateTimeOffset now)
    {
        if (!Owns(dispatch.Grant, now) || Terminal || PendingFailure || EvidenceCheckAt is not null || Control != InstanceControl.None ||
            WorkflowDeadline <= Floor || dispatch.Deadline <= Floor) return false;
        if (Attempts is not null && (!Attempts.TryGetValue(dispatch.Operation, out var coordinate) ||
            coordinate.AwaitingRetry || coordinate.Generation != dispatch.Generation || coordinate.Ordinal != dispatch.Attempt ||
            coordinate.Deadline != dispatch.Deadline)) return false;
        if (dispatch.Protected && (Attempts is null ? dispatch.EvidenceCorrelation is not null :
            !ExcludesProtectedBody(dispatch.Operation, Attempts[dispatch.Operation]))) return false;
        // Protected replay needs an exact prior return. Expired heartbeats prove no such thing.
        if (dispatch.Protected && Activity.Values.Any(row => row.Returned is null &&
            row.Dispatch.Protected && row.Dispatch.Operation == dispatch.Operation)) return false;
        if (!Activity.TryAdd(dispatch.Id, new(dispatch, Floor + Window, AdmittedAt: Floor))) return false;
        if (dispatch.Protected && Attempts is not null)
            Attempts[dispatch.Operation] = Attempts[dispatch.Operation] with
                { DispatchAdmitted = true, LastProtectedDispatch = dispatch };
        // A redispatch is a new physical identity, even at the same logical ordinal.
        foreach (var (id, previous) in Activity)
            if (id != dispatch.Id && !previous.Residual && previous.Dispatch.Operation == dispatch.Operation)
            {
                Activity[id] = previous with { Residual = true };
                FreezeOrdinary(id);
            }
        return true;
    }

    // Reserve the final control decision before the first irreversible close.
    // A local item outcome may be suppressed but its ticket duty survives.
    internal bool ElectStop(ExecutionGrant grant, InstanceControl winner, Guid[] intents, DateTimeOffset now)
    {
        if (!Owns(grant, now) || Current != grant || Terminal || PendingFailure || intents.Length == 0 ||
            !Settlements.Keys.ToHashSet().SetEquals(intents)) return false;
        if (ElectedStop is { } prior) return winner == prior;
        var permitted = WorkflowDeadline <= Floor ? InstanceControl.Deadline : Control;
        if (winner != permitted) return false;
        ElectedStop = Control = winner;
        FreezeOrdinaryDispatches();
        return true;
    }

    internal bool DeferSettlement(ExecutionGrant owner, Guid id, SettlementCheck expected,
        DateTimeOffset now, string reason)
    {
        if (!Owns(owner, now) || Current != owner || Settlements.GetValueOrDefault(id) != expected ||
            expected.Due > Floor) return false;
        var revision = checked(expected.Revision + 1);
        var seconds = expected.Revision >= 4 ? 30 : 1 << (int)expected.Revision;
        Settlements[id] = expected with { Due = Floor.AddSeconds(seconds), Revision = revision, Reason = reason };
        AuditSettlement(id, expected.Revision, revision, reason, revision > 4 ? "probe" : "deferred");
        return true;
    }

    private void AuditSettlement(Guid id, long from, long to, string reason, string outcome) =>
        SettlementHistory.Add(new(id, Current?.Boot ?? Guid.Empty, Floor, from, to, reason, outcome));

    internal bool IsCurrent(PhysicalDispatch dispatch) =>
        Activity.TryGetValue(dispatch.Id, out var row) && row.Dispatch == dispatch &&
        !row.Residual && row.Returned is null;

    internal bool ObserveActivity(PhysicalDispatch dispatch, DateTimeOffset now)
    {
        if (dispatch.Grant.Store != Store || dispatch.Grant.Instance != Instance) return false;
        now = Observe(now);
        if (!Activity.TryGetValue(dispatch.Id, out var row) || row.Dispatch != dispatch ||
            row.Returned is not null || row.OrdinaryExpired || row.Until <= now) return false;
        Activity[dispatch.Id] = row with { Until = now + Window };
        return true;
    }

    internal bool RecordReturn(PhysicalDispatch dispatch, DateTimeOffset now)
    {
        if (dispatch.Grant.Store != Store || !Activity.TryGetValue(dispatch.Id, out var row) ||
            row.Dispatch != dispatch) return false;
        if (row.Returned is not null) return true;
        var returned = Observe(now);
        if (row.Ordinary is { } receipt) WakeOrdinary(receipt.Admission);
        Activity[dispatch.Id] = row with { Returned = returned,
            OrdinaryExpired = row.OrdinaryExpired || row.Ordinary is not null && returned >= row.OrdinaryUntil };
        if (!Terminal && Control != InstanceControl.None) RecoverAt = Floor;
        return true;
    }

    internal bool CanReserve(string partition, DateTimeOffset now)
    {
        if (Purged || Terminal || PendingFailure || Partition is not null && Partition != partition) return false;
        now = Observe(now);
        if (Control == InstanceControl.None && !(WorkflowDeadline <= now)) return true;
        // Cold promotion cannot withdraw a stopped FIFO head. Persist a wake
        // for its owner even when this detached reservation is rejected.
        SignalReservation();
        return false;
    }

    internal void SignalReservation()
    {
        if (Epoch == 0 || Terminal || Purged) return;
        DrivePending = true;
        if (Current is null) RecoverAt = Floor;
    }

    internal bool IsActive(DateTimeOffset now)
    {
        now = Observe(now);
        return Activity.Values.Any(row => !row.Residual && row.Returned is null && row.Until > now);
    }

    internal bool Allows(ProviderCommitBatch batch, DateTimeOffset now)
    {
        if (Purged) return false;
        if (batch.Owner is not { } grant) return Epoch == 0;
        if (!Owns(grant, now) || batch.StreamId.InstanceId.Value != Instance) return false;
        // Repeat the physical exclusion check at the append lock before starting
        // a new protected attempt's budget. Ordinary sibling writes carry no marker.
        if (batch.OwnerCurrentAttempts is { } positions)
            foreach (var (operation, position) in positions)
                if (position.DispatchAdmitted == false &&
                    !CanAdmitProtectedAttempt(operation, position.Generation, position.Ordinal)) return false;
        if (batch.OwnerDecision is { } decision)
        {
            var issued = decision.Dispatch;
            if (!Owns(issued.Grant, now) || !Activity.TryGetValue(issued.Id, out var evidence) ||
                evidence.Dispatch != issued || evidence.Residual || evidence.OrdinaryExpired ||
                evidence.Ordinary is not null && !evidence.EntryConfirmed) return false;
            // A result prepared before the deadline can reach the append lock after it.
            // Leave the in-flight position intact for the driver's expiry election.
            if (!decision.Timeout && (issued.Deadline <= Floor || evidence.Returned is null)) return false;
        }
        if (batch.Events.Count == 0 && batch.Checkpoint is null) return true;
        var stop = batch.Events.OfType<WorkflowTerminalEvent>().LastOrDefault()?.Status;
        if (Settlements.Count != 0)
        {
            // A sibling may publish independently. Every removed duty (and
            // every duty at a terminal append) needs its own current receipt.
            var terminal = stop is not null || batch.Events.Any(e => e is WorkflowCompletedEvent);
            foreach (var (intent, check) in Settlements)
            {
                if (!terminal && (batch.Checkpoint is null ||
                    batch.OwnerSettlementIntents?.Contains(intent) == true)) continue;
                if (batch.OwnerVerifiedSettlements?.TryGetValue(intent, out var revision) != true ||
                    revision != check.Revision) return false;
            }
        }
        if (PendingFailure) return stop == WorkflowInstanceStatus.Failed;
        if (ElectedStop is { } winner)
            return stop == (winner switch
            {
                InstanceControl.Deadline => WorkflowInstanceStatus.TimedOut,
                InstanceControl.Termination => WorkflowInstanceStatus.Terminated,
                _ => WorkflowInstanceStatus.Cancelled
            });
        if (stop == WorkflowInstanceStatus.TimedOut) return true;
        if (WorkflowDeadline <= Floor && !Terminal) return false;
        if (stop == WorkflowInstanceStatus.Terminated) return true;
        if (Control == InstanceControl.Termination) return false;
        if (Control == InstanceControl.Cancellation)
            return stop == WorkflowInstanceStatus.Cancelled || batch.Events.Any(e => e is WorkflowCancellationRequestedEvent);
        return true;
    }

    internal void Committed(ProviderCommitBatch batch)
    {
        if (batch.Activation is { } activation) Activation = activation;
        // A dead pump's live delivery claim can exclude newer records for this
        // instance longer than the workflow deadline. Persist a separate reader
        // wake in the same transaction. Discovery never steals or acks the claim.
        if (Epoch != 0 && !Terminal && batch.OutboxRecords.Any(record => record.Kind == OutboxKinds.Continue))
            DrivePending = true;
        if (batch.OwnerCurrentAttempts is { } current)
        {
            var previousAttempts = Attempts;
            Attempts = new(current, StringComparer.Ordinal);
            // An unrelated checkpoint (for example a sibling return) cannot undo a physical admission.
            foreach (var (operation, next) in current)
                if (previousAttempts?.GetValueOrDefault(operation) is { } previous &&
                    previous.Generation == next.Generation && previous.Ordinal == next.Ordinal)
                    Attempts[operation] = next.AwaitingRetry
                        ? previous with { AwaitingRetry = true }
                        : next with
                        {
                            DispatchAdmitted = previous.DispatchAdmitted,
                            LastProtectedDispatch = previous.LastProtectedDispatch
                        };
            foreach (var (id, row) in Activity)
            {
                if (row.Residual) continue;
                if (!current.TryGetValue(row.Dispatch.Operation, out var coordinate) || coordinate.AwaitingRetry ||
                    coordinate.Ordinal != row.Dispatch.Attempt || coordinate.Generation != row.Dispatch.Generation ||
                    batch.OwnerDecision?.Dispatch.Id == id)
                {
                    Activity[id] = row with { Residual = true };
                    FreezeOrdinary(id);
                }
            }
        }
        if (batch.Checkpoint is { } checkpoint)
        {
            Reserved = checkpoint.RuntimeState.ActiveResourceTickets.Count != 0;
            ProtectedHead = batch.OwnerProtectedHead;
            EvidenceCheckAt = null;
        }
        if (batch.OwnerCleanupPending is { } pending) CleanupPending = pending;
        WorkflowDeadline ??= batch.OwnerDeadline;
        if (batch.OwnerConfirmedTokens is { } tokens) PendingConfirmations.ExceptWith(tokens);
        if (batch.OwnerSettlementIntents is { } intents)
        {
            foreach (var id in Settlements.Keys.Where(key => !intents.Contains(key)).ToArray())
            {
                var check = Settlements[id];
                AuditSettlement(id, check.Revision, checked(check.Revision + 1), "released", "published");
                Settlements.Remove(id);
            }
            foreach (var id in intents)
                if (Settlements.TryAdd(id, new SettlementCheck(Floor, 0, null, Store)))
                    AuditSettlement(id, -1, 0, "pending", "elected");
            AwaitingReleaseAt = batch.OwnerAwaitingRelease ? AwaitingReleaseAt ?? Floor.AddSeconds(2) : null;
        }
        if (batch.Checkpoint is not null) PendingFailure = batch.OwnerFailureElected;
        if (PendingFailure) FreezeOrdinaryDispatches();
        if (batch.Events.Any(e => e is WorkflowCancellationRequestedEvent))
        {
            AcknowledgeBy = null;
            RecoverAt = Until;
        }
        if (batch.Events.Any(e => e is WorkflowCompletedEvent or WorkflowTerminalEvent))
        {
            AcknowledgeBy = null;
            Terminal = true;
            FreezeOrdinaryDispatches();
            Settlements.Clear();
            AwaitingReleaseAt = null;
            PendingFailure = false;
            ElectedStop = null;
            DrivePending = false;
            Control = InstanceControl.None;
            RecoverAt = CleanupPending ? Floor : null;
        }
        if (batch.Ordinary is { Policy.Local: true } local) RecordOrdinary(batch, local, Floor);
        if (Terminal || PendingFailure || Control != InstanceControl.None ||
            OrdinaryWaits is not null && batch.Events.Any(e => e is WorkflowContinuedAsNewEvent))
            RemoveOrdinaryWaits(null);
        else if (batch.WaitIds is { } retained)
        {
            RemoveOrdinaryWaits(retained);
            if (batch.Parked is { } wait)
            {
                (OrdinaryWaits ??= [])[wait.Id] = wait;
                if (!batch.OutboxRecords.Any(x => x.Kind == OutboxKinds.Continue)) DrivePending = false;
            }
        }
    }

    internal static Result<AppendEventsResult> Conflict() =>
        Result<AppendEventsResult>.Failure(new WorkflowConcurrencyException("Workflow execution authority was superseded."));
}

[JsonSerializable(typeof(InstanceAuthority))]
internal sealed partial class InstanceAuthorityJson : JsonSerializerContext;
