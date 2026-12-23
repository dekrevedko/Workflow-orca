using OrcaCore.Providers.SqlServer.Internal.Conversion;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal sealed partial class DagRunSqlStore
{
    // The maintenance-only importer already owns a serializable transaction on a blocked
    // or sealed target. It can only verify this view, never open or repair it.
    internal static async Task<byte[]> VerifyImportedDagAsync(OfflineStore target, DagSqlTarget head,
        CancellationToken token)
    {
        var view = new DagRunSqlStore(() => throw new NotSupportedException(), true, target.Prefix, new(), _ => false);
        var replay = new RepairProjection();
        var report = await view.VerifyViewAsync(target.Connection, target.Transaction, head.Incarnation, head.RunId,
            head.Version, head.Digest, token, replay).ConfigureAwait(false);
        if (report.Status != DagVerificationStatus.Verified || report.Plan is null)
            throw new InvalidDataException($"DAG replay rejected {head.RunId:D} ({report.Reason}).");
        var now = await view.DatabaseTimeAsync(target.Connection, target.Transaction, token).ConfigureAwait(false);
        if (!await view.CheckDutiesAsync(target.Connection, target.Transaction, replay.Snapshot, head.Incarnation,
                now, token).ConfigureAwait(false))
            throw new InvalidDataException($"DAG duties rejected for {head.RunId:D}.");
        return Convert.FromHexString(report.Plan);
    }
}
