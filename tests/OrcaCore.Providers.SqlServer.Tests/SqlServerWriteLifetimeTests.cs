using System.Runtime.ExceptionServices;
using Microsoft.Data.SqlClient;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerWriteLifetimeTests(SqlServerContainerFixture container)
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (var body in new[] { "Success", "Sql", "Domain", "Cancellation", "AcquireSql", "AcquireDomain" })
        foreach (var cleanup in new[] { 0, 1, 2, 3 })
        foreach (var asynchronous in new[] { false, true })
            yield return [body, cleanup, asynchronous];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task WriteLifetime_PreservesBodySqlAndExistingFallback(string body, int cleanup, bool asynchronous)
    {
        var token = TestContext.Current.CancellationToken;
        await using var native = new SqlConnection(container.ConnectionString);
        await native.OpenAsync(token);
        await using var command = new SqlCommand("throw 51045, 'Native SQL error for document lifetime selection', 1;", native);
        var sql = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync(token));
        Assert.Equal(51045, sql.Number);
        var domain = new DomainFailure();
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        Exception? original = body switch
        {
            "Sql" or "AcquireSql" => sql,
            "Domain" or "AcquireDomain" => domain,
            "Cancellation" => new OperationCanceledException(canceled.Token),
            _ => null
        };
        var transactionError = new IOException("transaction cleanup");
        var connectionError = new IOException("connection cleanup");
        var order = new List<string>();
        var transaction = new DisposalProbe("transaction", order, (cleanup & 1) != 0 ? transactionError : null, asynchronous);
        var connection = new DisposalProbe("connection", order, (cleanup & 2) != 0 ? connectionError : null, asynchronous);
        var acquired = !body.StartsWith("Acquire", StringComparison.Ordinal);
        var result = 0;
        var escaped = await Record.ExceptionAsync(async () => result = await SqlServerWriteLifetime.ExecuteAsync(
            connection,
            async () =>
            {
                if (asynchronous) await Task.Yield();
                if (!acquired) ExceptionDispatchInfo.Capture(original!).Throw();
                return transaction;
            },
            async _ =>
            {
                if (asynchronous) await Task.Yield();
                if (original is not null) ExceptionDispatchInfo.Capture(original).Throw();
                return 37;
            }));
        var expected = body == "Sql" ? sql : (cleanup & 2) != 0 ? connectionError :
            acquired && (cleanup & 1) != 0 ? transactionError : original;
        Assert.Same(expected, escaped);
        Assert.Equal(acquired ? new[] { "transaction", "connection" } : ["connection"], order);
        Assert.Equal(1, connection.Calls);
        Assert.Equal(acquired ? 1 : 0, transaction.Calls);
        if (expected is null) Assert.Equal(37, result);
        if (body == "Sql")
        {
            Assert.Contains("SqlCommand", sql.StackTrace, StringComparison.Ordinal);
            var diagnostic = Assert.IsType<SqlServerWriteLifetime.CleanupDiagnostics>(sql.Data[SqlServerWriteLifetime.CleanupDataKey]);
            Assert.Same(diagnostic, SqlServerWriteLifetime.GetCleanupDiagnostics(sql));
            Assert.Equal(1, diagnostic.SchemaVersion);
            Assert.True(diagnostic.TransactionAttempted && diagnostic.ConnectionAttempted);
            Assert.Null(diagnostic.ReportingFailure);
            var expectedFailures = new List<Exception>();
            if ((cleanup & 1) != 0) expectedFailures.Add(transactionError);
            if ((cleanup & 2) != 0) expectedFailures.Add(connectionError);
            Assert.Equal(expectedFailures, diagnostic.Failures.Select(row => row.Error));
            Assert.Equal(order.Where(phase => phase == "transaction" ? (cleanup & 1) != 0 : (cleanup & 2) != 0),
                diagnostic.Failures.Select(row => row.Phase));
        }
        else Assert.False(sql.Data.Contains(SqlServerWriteLifetime.CleanupDataKey));

        // A mapped domain failure must not hide a later cleanup error.
        if (body == "Domain")
            Assert.Equal(cleanup == 0, escaped is DomainFailure);
        TestContext.Current.TestOutputHelper!.WriteLine($"WRITE_LIFETIME={body}/{cleanup}/{asynchronous}; acquired={acquired}; disposed={string.Join(',', order)}; escaped={escaped?.GetType().FullName}");
    }

    [Fact]
    public async Task ExistingDiagnosticSlot_IsRetainedWithoutMaskingPrimaryOrSkippingDisposal()
    {
        await using var native = new SqlConnection(container.ConnectionString);
        await native.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqlCommand("throw 51045, 'Native SQL collision probe', 1;", native);
        foreach (var mode in new[] { "object-collision", "typed-collision", "reused", "self-reference", "cleanup-sql" })
        {
            var sql = await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            object? saved = mode switch
            {
                "object-collision" => new object(),
                "typed-collision" => new SqlServerWriteLifetime.CleanupDiagnostics(1, true, true, null, []),
                _ => null
            };
            if (saved is not null) sql.Data[SqlServerWriteLifetime.CleanupDataKey] = saved;
            var order = new List<string>();
            var connection = new DisposalProbe("connection", order, mode == "cleanup-sql" ? null : new IOException("connection"), true);
            var transaction = new DisposalProbe("transaction", order,
                mode is "self-reference" or "cleanup-sql" ? sql : new IOException("transaction"), false);
            var escaped = await Record.ExceptionAsync(() => SqlServerWriteLifetime.ExecuteAsync<DisposalProbe, int>(connection,
                () => Task.FromResult(transaction), _ => mode == "cleanup-sql" ? Task.FromResult(37) : Task.FromException<int>(sql)));
            Assert.Same(sql, escaped);
            Assert.Equal(new[] { "transaction", "connection" }, order);
            if (mode == "cleanup-sql") Assert.Null(SqlServerWriteLifetime.GetCleanupDiagnostics(sql));
            else if (mode == "reused")
            {
                var first = Assert.IsType<SqlServerWriteLifetime.CleanupDiagnostics>(SqlServerWriteLifetime.GetCleanupDiagnostics(sql));
                Assert.Null(first.ReportingFailure);
                sql.Data.Remove(SqlServerWriteLifetime.CleanupDataKey);
                order.Clear();
                escaped = await Record.ExceptionAsync(() => SqlServerWriteLifetime.ExecuteAsync<DisposalProbe, int>(connection,
                    () => Task.FromResult(transaction), _ => Task.FromException<int>(sql)));
                Assert.Same(sql, escaped);
                Assert.Equal(new[] { "transaction", "connection" }, order);
                Assert.NotNull(SqlServerWriteLifetime.GetCleanupDiagnostics(sql)!.ReportingFailure);
            }
            else
            {
                Assert.NotNull(SqlServerWriteLifetime.GetCleanupDiagnostics(sql)!.ReportingFailure);
                if (saved is not null) Assert.Same(saved, sql.Data[SqlServerWriteLifetime.CleanupDataKey]);
            }
            TestContext.Current.TestOutputHelper!.WriteLine($"WRITE_LIFETIME_DIAGNOSTIC={mode}; disposed={string.Join(',', order)}; escaped={escaped!.GetType().FullName}");
        }
    }

    private sealed class DomainFailure : Exception;

    private sealed class DisposalProbe(string name, List<string> order, Exception? error, bool asynchronous) : IAsyncDisposable
    {
        internal int Calls { get; private set; }
        public ValueTask DisposeAsync()
        {
            Calls++; order.Add(name);
            if (asynchronous) return LaterAsync();
            if (error is not null) throw error;
            return ValueTask.CompletedTask;
        }
        private async ValueTask LaterAsync()
        {
            await Task.Yield();
            if (error is not null) throw error;
        }
    }
}
