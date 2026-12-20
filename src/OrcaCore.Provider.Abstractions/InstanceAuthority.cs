using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Primitives;
using System.Text.Json.Serialization;

namespace OrcaCore.Abstractions.Providers;

internal enum InstanceControl { None, Cancellation, Termination, Deadline }

internal sealed record ExecutionGrant(Guid Store, Guid Instance, Guid Boot, long Epoch, long Revision,
    long ControlRevision, InstanceControl Control);

internal sealed record PhysicalDispatch(Guid Id, ExecutionGrant Grant, long Generation, string Operation,
    int Attempt, bool Protected, DateTimeOffset? Deadline = null);
internal sealed record AttemptPosition(long Generation, int Ordinal, DateTimeOffset? Deadline);
internal sealed record DispatchDecision(PhysicalDispatch Dispatch, bool Timeout);

internal sealed record ActivityEvidence(PhysicalDispatch Dispatch, DateTimeOffset Until,
    DateTimeOffset? Returned = null, bool Residual = false);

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
    internal DateTimeOffset? NextRecoveryAt =>
        !Terminal && !Purged && !PendingFailure && Control != InstanceControl.Deadline &&
        WorkflowDeadline is { } due && (RecoverAt is null || due < RecoverAt) ? due : RecoverAt;

    public InstanceControl Control { get; set; }
    public Dictionary<string, AttemptPosition>? Attempts { get; set; }
    public Dictionary<Guid, ActivityEvidence> Activity { get; set; } = [];
    public bool Terminal { get; set; }
    public bool PendingFailure { get; set; }
    public bool CleanupPending { get; set; }
    public bool Purged { get; set; }
    public bool Reserved { get; set; }

    internal bool CanMaintain(DateTimeOffset now) => !Purged && !CleanupPending && !Reserved &&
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
        var escalate = !Terminal && !PendingFailure && request > Control;
        if (Current is not null && now < Until && !escalate && !(AcknowledgeBy <= now)) return null;
        if (escalate)
        {
            ControlRevision = checked(ControlRevision + 1);
            Control = request;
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
        return Current = new(Store, Instance, boot, Epoch, 1, ControlRevision, Control);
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
        RecoverAt = DrivePending && !Terminal ? Floor :
            CleanupPending || !Terminal && (retry || Control != InstanceControl.None) ? Floor.AddSeconds(1) : null;
        return true;
    }

    internal bool Admit(PhysicalDispatch dispatch, DateTimeOffset now)
    {
        if (!Owns(dispatch.Grant, now) || Terminal || Control != InstanceControl.None ||
            WorkflowDeadline <= Floor || dispatch.Deadline <= Floor) return false;
        if (Attempts is not null && (!Attempts.TryGetValue(dispatch.Operation, out var coordinate) ||
            coordinate.Generation != dispatch.Generation || coordinate.Ordinal != dispatch.Attempt ||
            coordinate.Deadline != dispatch.Deadline)) return false;
        // Protected replay needs an exact prior return. Expired heartbeats prove no such thing.
        if (dispatch.Protected && Activity.Values.Any(row => row.Returned is null &&
            row.Dispatch.Protected && row.Dispatch.Operation == dispatch.Operation)) return false;
        if (!Activity.TryAdd(dispatch.Id, new(dispatch, Floor + Window))) return false;
        // A redispatch is a new physical identity, even at the same logical ordinal.
        foreach (var (id, previous) in Activity)
            if (id != dispatch.Id && !previous.Residual && previous.Dispatch.Operation == dispatch.Operation)
                Activity[id] = previous with { Residual = true };
        return true;
    }

    internal bool IsCurrent(PhysicalDispatch dispatch) =>
        Activity.TryGetValue(dispatch.Id, out var row) && row.Dispatch == dispatch &&
        !row.Residual && row.Returned is null;

    internal bool ObserveActivity(PhysicalDispatch dispatch, DateTimeOffset now)
    {
        if (dispatch.Grant.Store != Store || dispatch.Grant.Instance != Instance) return false;
        now = Observe(now);
        if (!Activity.TryGetValue(dispatch.Id, out var row) || row.Dispatch != dispatch ||
            row.Returned is not null || row.Until <= now) return false;
        Activity[dispatch.Id] = row with { Until = now + Window };
        return true;
    }

    internal bool RecordReturn(PhysicalDispatch dispatch, DateTimeOffset now)
    {
        if (dispatch.Grant.Store != Store || !Activity.TryGetValue(dispatch.Id, out var row) ||
            row.Dispatch != dispatch) return false;
        if (row.Returned is not null) return true;
        Activity[dispatch.Id] = row with { Returned = Observe(now) };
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
        if (batch.OwnerDecision is { } decision)
        {
            var issued = decision.Dispatch;
            if (!Owns(issued.Grant, now) || !Activity.TryGetValue(issued.Id, out var evidence) ||
                evidence.Dispatch != issued || evidence.Residual) return false;
            // A result prepared before the deadline can reach the append lock after it.
            // Leave the in-flight position intact for the driver's expiry election.
            if (!decision.Timeout && (issued.Deadline <= Floor || evidence.Returned is null)) return false;
        }
        if (batch.Events.Count == 0 && batch.Checkpoint is null) return true;
        var stop = batch.Events.OfType<WorkflowTerminalEvent>().LastOrDefault()?.Status;
        if (PendingFailure) return stop == WorkflowInstanceStatus.Failed;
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
            Attempts = new(current, StringComparer.Ordinal);
            foreach (var (id, row) in Activity)
            {
                if (row.Residual) continue;
                if (!current.TryGetValue(row.Dispatch.Operation, out var coordinate) ||
                    coordinate.Ordinal != row.Dispatch.Attempt || coordinate.Generation != row.Dispatch.Generation ||
                    batch.OwnerDecision?.Dispatch.Id == id)
                    Activity[id] = row with { Residual = true };
            }
        }
        if (batch.Checkpoint is { } checkpoint) Reserved = checkpoint.RuntimeState.ActiveResourceTickets.Count != 0;
        if (batch.OwnerCleanupPending is { } pending) CleanupPending = pending;
        WorkflowDeadline ??= batch.OwnerDeadline;
        PendingFailure = batch.OwnerFailureElected;
        if (batch.Events.Any(e => e is WorkflowCancellationRequestedEvent))
        {
            AcknowledgeBy = null;
            RecoverAt = Until;
        }
        if (batch.Events.Any(e => e is WorkflowCompletedEvent or WorkflowTerminalEvent))
        {
            AcknowledgeBy = null;
            Terminal = true;
            DrivePending = false;
            Control = InstanceControl.None;
            RecoverAt = CleanupPending ? Floor : null;
        }
    }

    internal static Result<AppendEventsResult> Conflict() =>
        Result<AppendEventsResult>.Failure(new WorkflowConcurrencyException("Workflow execution authority was superseded."));
}

[JsonSerializable(typeof(InstanceAuthority))]
internal sealed partial class InstanceAuthorityJson : JsonSerializerContext;
