using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStateEngine
{
    private readonly RecoveryLedger recovery = new();
    private DocumentRecovery Recovery => new(recovery, inbox, definitionFanoutTargets, inboxRouteRevisions,
        summaries, checkpoints, subscriptions, AuthorityFor);

    internal InstanceAuthority? RecoveryAuthority { get; set; }
    private InstanceAuthority? AuthorityFor(Guid id) => RecoveryAuthority?.Instance == id ? RecoveryAuthority : null;
    internal Guid? RecoveryTarget(Guid id) => recovery.Episodes.GetValueOrDefault(id)?.Target;

    internal RecoveryResponse ExecuteRecovery(RecoveryRequest request, Guid store)
    {
        var now = GetClaimTime();
        return recovery.Execute(request, store, now, episode => Repair(request, episode, now));
    }

    private RepairDecision Repair(RecoveryRequest request, FailureEpisode episode, DateTimeOffset now)
    {
        if (episode.Publication is not { } publication) return Recovery.Repair(request, episode, now);
        var key = new OutboxRecordId(publication);
        var stored = outbox.GetValueOrDefault(key);
        var decision = RecoveryRules.Outbox(request, episode, stored?.Write, stored?.State ?? default, now, out var scheduled);
        if (scheduled is not null)
            outbox[key] = stored! with
            {
                Write = scheduled, State = OutboxRecordState.Pending, ClaimedUntil = null,
                PoisonCode = null, PoisonDetail = null
            };
        return decision;
    }

    internal bool RecordedRefusal { get; private set; }

    // A lease may have been abandoned before dispatch. A later worker cannot inherit
    // expired transport proof. Preserve the old attempt ordinal and the failure budget.
    private void RefuseUnsafeRedrives(OutboxClaimRequest request, DateTimeOffset now)
    {
        foreach (var entry in outbox.Values.Where(row => row.Write.Generation > 0 &&
                     row.Write.Kind == OutboxKinds.WorkflowEvent && OutboxStoreRules.IsOutboxClaimable(row.State, row.ClaimedUntil, now) &&
                     RecoveryRules.CanClaim(row.Write, request.Capabilities, now) &&
                     CanClaim(row, request.Capabilities)).ToArray())
        {
            if (RecoveryRules.SendRefusal(entry.Write, request.Capabilities?.Destination, now) is { } reason)
                Refuse(entry, reason, now);
        }
    }

    private void Refuse(StoredOutboxRecord record, string reason, DateTimeOffset now, string? detail = null)
    {
        recovery.Poison(record.Write, record.InstanceId.Value, reason, detail, now);
        outbox[record.Write.OutboxRecordId] = record with
        {
            State = OutboxRecordState.Poisoned, ClaimedUntil = null, PoisonCode = reason, PoisonDetail = detail
        };
        RecordedRefusal = true;
    }

    public Task<bool> BeginSendAsync(OutboxWrite claim, string? destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (CurrentClaim(claim.OutboxRecordId, claim.DispatchAttempt) is not { } record ||
                record.Write.Kind != OutboxKinds.WorkflowEvent || claim.Kind != record.Write.Kind ||
                claim.Generation != record.Write.Generation || record.Write.EnteredAttempt == claim.DispatchAttempt ||
                !claim.Payload.AsSpan().SequenceEqual(record.Write.Payload)) return Task.FromResult(false);
            var now = GetClaimTime();
            if (RecoveryRules.SendRefusal(record.Write, destination, now) is { } refusal)
            {
                Refuse(record, refusal, now);
                return Task.FromResult(false);
            }

            outbox[claim.OutboxRecordId] = record with
            {
                Write = record.Write with { MayHaveSent = true, EnteredAttempt = claim.DispatchAttempt }
            };
            return Task.FromResult(true);
        }
    }

    private void ExternalFailure(StoredOutboxRecord record, bool permanent, string code, string? detail)
    {
        var now = GetClaimTime();
        var failed = RecoveryRules.Failure(record.Write, now, permanent, out var poison);
        if (poison) recovery.Poison(failed, record.InstanceId.Value, code, detail, now);
        outbox[record.Write.OutboxRecordId] = record with
        {
            Write = failed, State = poison ? OutboxRecordState.Poisoned : OutboxRecordState.Retryable,
            ClaimedUntil = null, PoisonCode = poison ? code : null, PoisonDetail = poison ? detail : null
        };
    }
}
