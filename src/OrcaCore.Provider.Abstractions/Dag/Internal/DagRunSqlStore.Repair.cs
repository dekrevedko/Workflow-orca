using System.Data;
using System.Data.Common;
using System.Text;
using OrcaCore.Abstractions.Durable.Dag;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal sealed record DagSqlTarget(Guid Incarnation, Guid RunId, long Version, string Digest);

internal enum DagRepairCut { None, BeforeWrite, AfterPayload, BeforeCommit, AfterCommit }

internal sealed partial class DagRunSqlStore
{
    private sealed class RepairProjection
    {
        internal string Header { get; set; } = null!;
        internal DagRunSnapshotV1 Snapshot { get; set; } = null!;
        internal byte[] Payload { get; set; } = null!;
    }

    internal Task<DagVerificationReport> PrepareAsync(DagSqlTarget target, DagRunSqlStore backup,
        bool confirmed, CancellationToken token) =>
        MaintenanceAsync(target, backup, confirmed, null, DagRepairCut.None, token);

    internal Task<DagVerificationReport> RepairAsync(DagSqlTarget target, DagRunSqlStore backup,
        bool confirmed, string plan, CancellationToken token, DagRepairCut cut = DagRepairCut.None) =>
        MaintenanceAsync(target, backup, confirmed, plan ?? "", cut, token);

    private async Task<DagVerificationReport> MaintenanceAsync(DagSqlTarget target, DagRunSqlStore backup,
        bool confirmed, string? plan, DagRepairCut cut, CancellationToken cancellationToken)
    {
        DagVerificationReport Refuse(string reason) =>
            new(target.RunId, DagVerificationStatus.ConflictingEvidence, reason);

        if (!confirmed || backup is null || backup.IsSqlServer != sqlServer)
            return Refuse("isolation-or-backup");
        if (target.Incarnation == Guid.Empty || target.RunId == Guid.Empty ||
            target.Version is < 1 or > DagRunHistoryVerifier.MaximumEvents || !DagRunStoreRules.LowerHash(target.Digest))
            return Refuse("invalid-target");
        if (plan is not null && (plan.Length != 128 || !DagRunStoreRules.LowerHash(plan[..64]) ||
                                 !DagRunStoreRules.LowerHash(plan[64..])))
            return Refuse("invalid-plan");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var token = budget.Token;
        var committing = false;
        try
        {
            await using var live = createConnection();
            await using var restored = backup.OpenMaintenanceConnection();
            await live.OpenAsync(token).ConfigureAwait(false);
            await restored.OpenAsync(token).ConfigureAwait(false);
            await using var tx = await live.BeginTransactionAsync(
                sqlServer ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
            await using var read = await restored.BeginTransactionAsync(
                sqlServer ? IsolationLevel.Serializable : IsolationLevel.RepeatableRead, token).ConfigureAwait(false);

            var original = await backup.PinStoreAsync(restored, read, true, token).ConfigureAwait(false);
            var current = await PinStoreAsync(live, tx, false, token).ConfigureAwait(false);
            if (original.Coordinate == current.Coordinate) return Refuse("same-store");
            if (!original.Tables.SequenceEqual(current.Tables)) return Refuse("different-schema");

            await backup.LockStoreAsync(restored, read, original.Tables, true, token).ConfigureAwait(false);
            await LockStoreAsync(live, tx, current.Tables, false, token).ConfigureAwait(false);
            // Catalog observations made before lock acquisition are not authority to write.
            var locked = await ReadStoreScopeAsync(live, tx, token).ConfigureAwait(false);
            if (locked.Coordinate != current.Coordinate || !locked.Tables.SequenceEqual(current.Tables))
                return Refuse("changed-schema");

            var (store, run, version, digest) = target;
            var baseline = new RepairProjection();
            var trusted = await backup.VerifyViewAsync(restored, read, store, run, version, digest, token, baseline)
                .ConfigureAwait(false);
            if (trusted.Status != DagVerificationStatus.Verified) return Refuse("unverified-backup");
            var before = await backup.InventoryAsync(restored, read, original.Tables, run, baseline.Header, token)
                .ConfigureAwait(false);

            var candidate = new RepairProjection();
            var check = await VerifyViewAsync(live, tx, store, run, version, digest, token, candidate)
                .ConfigureAwait(false);
            if (check.Plan is null) return check;
            var now = await DatabaseTimeAsync(live, tx, token).ConfigureAwait(false);
            if (!await NoLiveTurnAsync(live, tx, now, token).ConfigureAwait(false))
                return Refuse("live-turn");
            if (await InventoryAsync(live, tx, current.Tables, run, candidate.Header, token)
                    .ConfigureAwait(false) != before)
                return Refuse("operational-evidence");
            if (!await CheckDutiesAsync(live, tx, candidate.Snapshot, store, now, token).ConfigureAwait(false))
                return Refuse("inconsistent-duties");

            // The first half identifies the original suspect bytes. The second binds them to both
            // coordinates and all immutable evidence. It remains checkable after a lost commit reply.
            var observed = plan?[..64] ?? check.Plan;
            var material = FormattableString.Invariant(
                $"dag-repair-v1\n{current.Coordinate}\n{original.Coordinate}\n{trusted.Plan}\n{before}\n{observed}\n");
            var identity = observed + DagRunStoreRules.Hash(Encoding.UTF8.GetBytes(material));
            if (plan is null) return check with { Plan = identity };
            if (identity != plan || check.Status == DagVerificationStatus.ProjectionMismatch && observed != check.Plan)
                return Refuse("stale-plan");
            if (check.Status == DagVerificationStatus.Verified)
                return check with { Reason = "unchanged", Plan = identity };

            if (cut == DagRepairCut.BeforeWrite) throw new IOException();
            await ReplaceProjectionAsync(live, tx, candidate, cut, token).ConfigureAwait(false);
            var written = new RepairProjection();
            var after = await VerifyViewAsync(live, tx, store, run, version, digest, token, written)
                .ConfigureAwait(false);
            if (after.Status != DagVerificationStatus.Verified ||
                await InventoryAsync(live, tx, current.Tables, run, written.Header, token).ConfigureAwait(false) != before)
                return Refuse("readback");
            if (cut == DagRepairCut.BeforeCommit) throw new IOException();
            token.ThrowIfCancellationRequested();
            committing = true;
            await tx.CommitAsync(token).ConfigureAwait(false);
            if (cut == DagRepairCut.AfterCommit) throw new IOException();
            return after with { Reason = "repaired", Plan = identity };
        }
        catch (Exception exception) when (DagRunHistoryVerifier.Malformed(exception) ||
            exception is DbException or IOException or TimeoutException or OperationCanceledException or InvalidCastException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Refuse(committing ? "commit-unknown" : "maintenance-aborted");
        }
    }

    private bool IsSqlServer => sqlServer;
    private DbConnection OpenMaintenanceConnection() => createConnection();

    // Exact write allowlist. No SaveStateAsync, normal append, lease operation or outbox staging.
    private async Task ReplaceProjectionAsync(DbConnection connection, DbTransaction transaction,
        RepairProjection candidate, DagRepairCut cut, CancellationToken token)
    {
        var run = candidate.Snapshot.RunId;
        if (await ExecuteAsync(connection, transaction,
                $"update {Table("dag_runs")} set checkpoint_payload=@checkpointBytes where run_id=@runId",
                token, ("checkpointBytes", candidate.Payload), ("runId", run)).ConfigureAwait(false) != 1)
            throw new InvalidDataException("DAG head disappeared.");
        if (cut == DagRepairCut.AfterPayload) throw new IOException();

        await ExecuteAsync(connection, transaction,
            $"delete from {Table("dag_run_nodes")} where run_id=@runId", token, ("runId", run)).ConfigureAwait(false);
        foreach (var node in candidate.Snapshot.Nodes)
        {
            token.ThrowIfCancellationRequested();
            await SaveNodeAsync(connection, transaction, candidate.Snapshot, node.Ordinal, token).ConfigureAwait(false);
        }
    }
}
