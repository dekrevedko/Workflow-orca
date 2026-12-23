using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;

namespace OrcaCore.Providers.SqlServer.Internal;

// Manages the SQL Server write transaction and connection lifetimes. A failed body does not establish commit outcome.
internal static class SqlServerWriteLifetime
{
    internal const string CleanupDataKey = "OrcaCore.SqlServer.DocumentWriteCleanup.v1";
    private static readonly ConditionalWeakTable<SqlException, ReportState> Reports = new();

    internal static async Task<TResult> ExecuteAsync<TTransaction, TResult>(
        IAsyncDisposable connection,
        Func<Task<TTransaction>> acquire,
        Func<TTransaction, Task<TResult>> body)
        where TTransaction : class, IAsyncDisposable
    {
        TTransaction? transaction = null;
        SqlException? primary = null;
        try
        {
            // Acquisition is outside the body-error policy, as with the original using scopes.
            transaction = await acquire().ConfigureAwait(false);
            try { return await body(transaction).ConfigureAwait(false); }
            catch (SqlException error) { primary = error; throw; }
        }
        finally
        {
            if (primary is null)
            {
                try
                {
                    if (transaction is not null) await transaction.DisposeAsync().ConfigureAwait(false);
                }
                finally { await connection.DisposeAsync().ConfigureAwait(false); }
            }
            else
            {
                var failures = new List<CleanupFailure>();
                string? reportingFailure = null;
                await DisposeAfterBodyFailureAsync(transaction!, "transaction").ConfigureAwait(false);
                await DisposeAfterBodyFailureAsync(connection, "connection").ConfigureAwait(false);
                var diagnostic = new CleanupDiagnostics(1, true, true, reportingFailure, failures.ToArray());
                try
                {
                    if (primary.Data.Contains(CleanupDataKey))
                        throw new InvalidOperationException("Document-write cleanup diagnostic slot already exists.");
                    primary.Data.Add(CleanupDataKey, diagnostic);
                }
                catch (Exception reportError)
                {
                    diagnostic = diagnostic with { ReportingFailure = "Diagnostic attachment failed." };
                    Report("attachment", reportError);
                }
                try { Reports.GetValue(primary, _ => new ReportState()).Record(diagnostic); }
                catch (Exception reportError) { Report("status", reportError); }

                async ValueTask DisposeAfterBodyFailureAsync(IAsyncDisposable resource, string phase)
                {
                    try { await resource.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception cleanupError)
                    {
                        if (ReferenceEquals(primary, cleanupError))
                            reportingFailure = "Cleanup rethrew the primary exception.";
                        else failures.Add(new(phase, cleanupError));
                        Report(phase, cleanupError);
                    }
                }
            }
        }
    }

    internal static CleanupDiagnostics? GetCleanupDiagnostics(SqlException error)
    {
        if (!Reports.TryGetValue(error, out var state) || state.Read() is not { } diagnostic) return null;
        return diagnostic.ReportingFailure is null && !ReferenceEquals(error.Data[CleanupDataKey], diagnostic)
            ? diagnostic with { ReportingFailure = "Diagnostic attachment changed." } : diagnostic;
    }

    private sealed class ReportState
    {
        private CleanupDiagnostics? diagnostic;
        private int ambiguous;
        internal void Record(CleanupDiagnostics value)
        {
            if (Interlocked.CompareExchange(ref diagnostic, value, null) is not null) Volatile.Write(ref ambiguous, 1);
        }
        internal CleanupDiagnostics? Read() => Volatile.Read(ref ambiguous) != 0
            ? diagnostic! with { ReportingFailure = "Exception reused across document-write reports." } : diagnostic;
    }

    private static void Report(string phase, Exception error)
    {
        // A listener or diagnostic failure must never change exception selection or skip disposal.
        try { Trace.TraceError("SQL Server document-write cleanup phase {0}, type {1}", phase, error.GetType().FullName); }
        catch (Exception) { }
    }

    internal sealed record CleanupFailure(string Phase, Exception Error);
    internal sealed record CleanupDiagnostics(int SchemaVersion, bool TransactionAttempted, bool ConnectionAttempted,
        string? ReportingFailure, IReadOnlyList<CleanupFailure> Failures);
}
