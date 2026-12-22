using System.Data.Common;
using System.Globalization;
#if ORCACORE_POSTGRESQL_DAG_STORE
using System.Text;
using Npgsql;
#else
using Microsoft.Data.SqlClient;
using OrcaCore.Providers.SqlServer.Internal;
#endif

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

// Compiled only by the non-packable provider executables. No DI, initialization, migration or worker startup.
internal static class DagRunSqlMaintenance
{
    private static async Task<int> Main(string[] args)
    {
#if !ORCACORE_POSTGRESQL_DAG_STORE
        if (args is ["--cutover", ..])
            return await OrcaCore.Providers.SqlServer.Internal.Conversion.CutoverCommand.RunAsync(args[1..])
                .ConfigureAwait(false);
#endif
        var connectionString = Environment.GetEnvironmentVariable("ORCACORE_DAG_CONNECTION_STRING");
        var backupConnection = Environment.GetEnvironmentVariable("ORCACORE_DAG_BACKUP_CONNECTION_STRING");
        var diagnostic = args is ["--dry-run", _, _, _, _, _];
        var prepare = args is ["--dry-run", _, _, _, _, _, "--protected-backup", _, "--quiesced", "--projection-only"];
        var apply = args is ["--apply", _, _, _, _, _, "--protected-backup", _, "--quiesced", "--projection-only", "--plan", _];
        if ((!diagnostic && !prepare && !apply) ||
            !diagnostic && (string.IsNullOrWhiteSpace(backupConnection) || string.IsNullOrWhiteSpace(args[7])) ||
            args is not [_, var schema, var store, var run, var version, var digest, ..] ||
            string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(schema) ||
            !Guid.TryParseExact(store, "D", out var incarnation) || incarnation == Guid.Empty ||
            !Guid.TryParseExact(run, "D", out var runId) || runId == Guid.Empty ||
            !long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var head) || head < 1 ||
            !DagRunStoreRules.LowerHash(digest))
        {
            Console.Error.WriteLine("Set ORCACORE_DAG_CONNECTION_STRING, then use " +
                "--dry-run <schema> <incarnation> <run-id> <head-version> <checkpoint-sha256>. " +
                "For offline repair also set ORCACORE_DAG_BACKUP_CONNECTION_STRING and append " +
                "--protected-backup <restored-schema> --quiesced --projection-only. Repeat with --apply and --plan <token>.");
            return 64;
        }

        DagVerificationReport report;
        try
        {
            var provider = OpenStore(connectionString, schema);
            if (diagnostic)
                report = await provider.VerifyAsync(incarnation, runId, head, digest, CancellationToken.None)
                    .ConfigureAwait(false);
            else
            {
                var target = new DagSqlTarget(incarnation, runId, head, digest);
                var backup = OpenStore(backupConnection!, args[7]);
                report = prepare
                    ? await provider.PrepareAsync(target, backup, true, CancellationToken.None).ConfigureAwait(false)
                    : await provider.RepairAsync(target, backup, true, args[11], CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (DagRunHistoryVerifier.Malformed(exception) ||
            exception is DbException or IOException or TimeoutException or OperationCanceledException or InvalidCastException)
        {
            // Driver errors may contain connection details and row values.
            report = new(runId, DagVerificationStatus.UnverifiableHistory, "provider-read-failed");
        }

        Console.WriteLine(FormattableString.Invariant(
            $"run={report.RunId:D} status={report.Status} reason={report.Reason} version={report.Version} plan={report.Plan}"));
        return report.Status switch
        {
            DagVerificationStatus.Verified => 0,
            DagVerificationStatus.ProjectionMismatch => 1,
            _ => 2
        };
    }

    internal static DagRunSqlStore OpenStore(string connectionString, string schema)
    {
#if ORCACORE_POSTGRESQL_DAG_STORE
        // PostgreSQL truncates long identifiers. A maintenance command must never silently change its target.
        if (Encoding.UTF8.GetByteCount(schema) > 63 || schema.Contains('\0'))
            throw new ArgumentException("Invalid schema.", nameof(schema));
        using var builder = new NpgsqlCommandBuilder();
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Enlist = false };
        return new(() => new NpgsqlConnection(settings.ConnectionString), false,
            builder.QuoteIdentifier(schema) + ".", new(), static _ => false);
#else
        var settings = new SqlConnectionStringBuilder(connectionString) { Enlist = false };
        return new(() => new SqlConnection(settings.ConnectionString), true,
            SqlServerSchema.QuoteSchema(schema) + ".", new(), static _ => false);
#endif
    }
}
