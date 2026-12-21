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
        var connectionString = Environment.GetEnvironmentVariable("ORCACORE_DAG_CONNECTION_STRING");
        if (args is not ["--dry-run", var schema, var store, var run, var version, var digest] ||
            string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(schema) ||
            !Guid.TryParseExact(store, "D", out var incarnation) || incarnation == Guid.Empty ||
            !Guid.TryParseExact(run, "D", out var runId) || runId == Guid.Empty ||
            !long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var head) || head < 1 ||
            !DagRunStoreRules.LowerHash(digest))
        {
            Console.Error.WriteLine("Set ORCACORE_DAG_CONNECTION_STRING, then use " +
                "--dry-run <schema> <incarnation> <run-id> <head-version> <checkpoint-sha256>");
            return 64;
        }

        DagVerificationReport report;
        try
        {
            var provider = OpenStore(connectionString, schema);
            report = await provider.VerifyAsync(incarnation, runId, head, digest, CancellationToken.None)
                .ConfigureAwait(false);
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
