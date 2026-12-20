using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Abstractions.Providers;

// The SQL Server workflow document and InMemory gate own the same state transitions.
// Callers hold both the workflow lock and the target authority (if one is involved).
internal sealed class DocumentRecovery(
    RecoveryLedger ledger,
    Dictionary<EventId, InboxRecord> roots,
    Dictionary<(EventId EventId, InstanceId InstanceId), InboxRecord> copies,
    Dictionary<InboxRouteKey, long> revisions,
    Dictionary<InstanceId, WorkflowProjectionSnapshot> summaries,
    Dictionary<InstanceId, CheckpointWrite> checkpoints,
    SubscriptionIndex subscriptions,
    Func<Guid, InstanceAuthority?> authority)
{
    internal InboxRecord Fail(InboxRecord row, string code, string? detail, DateTimeOffset now,
        int limit = 1, DateTimeOffset? retryAt = null, bool unboundStart = false)
    {
        if (row.State != InboxRecordState.Received ||
            !(unboundStart ? row.Generation == 0 : RecoveryRules.CanFail(row))) return row;
        if (!unboundStart && InboxFailureScope.Current?.Target is { } target)
        {
            var id = InstanceId.Parse(target.ToString());
            row = RecoveryRules.CaptureWait(row, authority(target), summaries.GetValueOrDefault(id), now);
        }

        var count = row.HandoffFailureCount + 1;
        row = row with
        {
            HandoffFailureCount = count, Revision = row.Revision + 1, FirstFailureAt = row.FirstFailureAt ?? now,
            LastFailureAt = now, HandoffRetryNotBefore = count < limit ? retryAt : null
        };
        return count >= limit ? Poison(row, code, detail, now, false) : row;
    }

    private InboxRecord Poison(InboxRecord row, string code, string? detail, DateTimeOffset now, bool closed)
    {
        row = row with
        {
            State = InboxRecordState.Poisoned, PoisonCode = code, PoisonDetail = detail,
            FirstFailureAt = row.FirstFailureAt ?? now, LastFailureAt = now, HandoffRetryNotBefore = null
        };
        ledger.Poison(row, now, closed);
        Advance(row.Route);
        return row;
    }

    internal void RejectStart(string key, DateTimeOffset now) =>
        RefreshUnbound(row => row.Envelope?.Route.StartIdempotencyKey == key, now);

    private void RefreshUnbound(Func<InboxRecord, bool> changed, DateTimeOffset now)
    {
        foreach (var episode in ledger.Episodes.Values.Where(e => e.Target is null &&
                     e.Direction == DeadLetterDirection.Inbox && e.Status == DeadLetterStatus.Open).ToArray())
        {
            var root = roots.GetValueOrDefault(EventId.Create(episode.EventId));
            if (root is { InstanceId: null } && root.AcceptanceSequence == episode.Order && changed(root))
                ledger.BindingChanged(episode.Id, now);
        }
    }

    internal void Commit(ProviderCommitBatch batch, DateTimeOffset now)
    {
        var id = batch.StreamId.InstanceId;
        var terminal = batch.InboxTargetPoisonOperations.Count != 0;
        if (batch.StartIdempotencyOperations.Count != 0 || batch.InboxRouteMutations.Count != 0)
            RefreshUnbound(row => batch.StartIdempotencyOperations.Any(s =>
                    s.IdempotencyKey == row.Envelope?.Route.StartIdempotencyKey) ||
                batch.InboxRouteMutations.Any(r => r.Route == row.Route), now);
        var snapshot = summaries.GetValueOrDefault(id);
        foreach (var operation in batch.InboxOperations.Where(x => x.State == InboxRecordState.Poisoned))
        {
            var copy = operation.TargetInstanceId is { } instance &&
                copies.ContainsKey((operation.EventId, instance));
            var stored = copy ? copies[(operation.EventId, operation.TargetInstanceId!)] : roots[operation.EventId];
            if (stored.State != InboxRecordState.Poisoned) continue;
            var failed = Poison(stored, stored.PoisonCode ?? "inbox-rejected", stored.PoisonDetail, now, terminal);
            if (copy) copies[(operation.EventId, operation.TargetInstanceId!)] = failed;
            else roots[operation.EventId] = failed;
        }

        // Stop a pinned redrive here, before a different wait can take it off the same route.
        if (terminal || batch.ProjectionOperations.Count != 0 && snapshot is not null)
        {
            foreach (var row in roots.Values.Where(r => r.State == InboxRecordState.Received &&
                         r.InstanceId?.Equals(id) == true && (terminal || r.Generation > 0)).ToArray())
            {
                if (!terminal && !RecoveryRules.LostWait(row, snapshot!)) continue;
                var failure = batch.InboxTargetPoisonOperations.FirstOrDefault();
                roots[row.EventId] = Poison(row with { Revision = row.Revision + 1 },
                    failure?.Code ?? "wait-replaced", failure?.Detail, now, true);
            }

            foreach (var (key, row) in copies.Where(p => p.Key.InstanceId.Equals(id) &&
                         p.Value.State == InboxRecordState.Received && (terminal || p.Value.Generation > 0)).ToArray())
            {
                if (!terminal && !RecoveryRules.LostWait(row, snapshot!)) continue;
                copies[key] = Poison(row with { Revision = row.Revision + 1 },
                    terminal ? DurableInboxPoisonCodes.FanoutTargetTerminal : "wait-replaced", null, now, true);
            }
        }

        subscriptions.Apply(batch, copies, revisions, now);
        if (terminal) ledger.Retire(id.Value, now);
        else if (snapshot is not null && batch.ProjectionOperations.Count != 0)
        {
            foreach (var episode in ledger.Episodes.Values.Where(e =>
                         e is { Status: DeadLetterStatus.Open, ClosureOnly: false, Binding: null, WaitId: not null } &&
                         e.Target == id.Value).ToArray())
                if (!snapshot.ActiveWaits.Any(wait => wait.WaitId.ToString() == episode.WaitId &&
                        wait.WaitSequence == episode.WaitSequence && wait.Subscription is null))
                    ledger.RetireWait(episode.Id, now);
        }
    }

    internal RepairDecision Repair(RecoveryRequest request, FailureEpisode episode, DateTimeOffset now)
    {
        var eventId = EventId.Create(episode.EventId);
        var id = episode.Target is { } target ? InstanceId.Parse(target.ToString()) : null;
        var copy = id is not null && copies.ContainsKey((eventId, id));
        var row = copy ? copies[(eventId, id!)] : roots.GetValueOrDefault(eventId);
        if (row is null || episode.Order != row.AcceptanceSequence) return RepairDecision.Conflict;

        var pending = id is null ? 0 : copies.Values.Count(r => r.State == InboxRecordState.Received &&
            id.Equals(r.InstanceId) && (r.BindingDigest is not null || !checkpoints.ContainsKey(id)));
        var runtime = id is null ? null : checkpoints.GetValueOrDefault(id)?.RuntimeState;
        var wait = runtime?.ActiveWaits.FirstOrDefault(w => w.WaitId.Equals(row.MatchedWaitId) &&
            w.WaitSequence == row.MatchedWaitSequence);
        // Null denotes a provably unbounded wait. Missing timer or checkpoint evidence fails closed.
        DateTimeOffset? deadline = wait switch
        {
            null => DateTimeOffset.MinValue,
            { TimeoutTimerId: null } => null,
            _ => runtime!.ActiveTimers.FirstOrDefault(t => t.TimerId.Equals(wait.TimeoutTimerId))?.FireAt
                ?? DateTimeOffset.MinValue
        };
        var decision = RecoveryRules.Inbox(request, episode, row, id is null ? null : authority(id.Value),
            id is null ? null : summaries.GetValueOrDefault(id),
            id is null || row.Envelope is null ? null : subscriptions.Find(id, row.Envelope), pending, now,
            out var scheduled, deadline);
        if (scheduled is not null)
        {
            if (copy) copies[(eventId, id!)] = scheduled;
            else roots[eventId] = scheduled;
            Advance(scheduled.Route);
        }
        return decision;
    }

    private void Advance(InboxRouteKey? route)
    {
        if (route is not null) revisions[route] = revisions.GetValueOrDefault(route) + 1;
    }
}
