using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerAdmissionTests(SqlServerContainerFixture database)
{
    [Fact]
    [Trait("AC", "AC-698")]
    public async Task SharedAdmission_RejectsBlockedCatalogAndCancelledAuthorityWithoutLeakingTheOnlyPoolSlot()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var options = new SqlConnectionStringBuilder(database.ConnectionString)
            { ApplicationName = schema, MaxPoolSize = 1, ConnectTimeout = 5 };
        await using var root = new ServiceCollection()
            .AddOrcaCoreSqlServerDurableProvider(new(options.ConnectionString, schema)).BuildServiceProvider();
        var store = root.GetRequiredService<IWorkflowEventStore>();
        // Request construction synchronously reads the catalog incarnation.
        void ReadCatalog() => GroupedContinuationProbe.Request(root, "plan", 1, 0, 1, 1);
        ReadCatalog();
        Assert.True(await StorageReservationProbe.TakeAsync(store, Guid.NewGuid(), token));
        var unopened = Guid.NewGuid();
        await using var holder = new SqlConnection(database.ConnectionString);
        await using var observer = new SqlConnection(database.ConnectionString);
        await holder.OpenAsync(token);
        await observer.OpenAsync(token);
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(token);
        await using var lookup = new SqlCommand("select object_id(@table, N'U')", holder, transaction);
        lookup.Parameters.AddWithValue("@table", $"[{schema}].orcacore_execution_store");
        var physical = Assert.IsType<int>(await lookup.ExecuteScalarAsync(token));
        await SqlServerSchema.AcquireTransactionLockAsync(holder, transaction,
            $"orcacore:{physical}:admission:store", token);

        var failure = Assert.Throws<SqlException>(ReadCatalog);
        Assert.Equal(51000, failure.Number);
        Assert.Contains("admission", failure.Message);
        Assert.Contains("result -1", failure.Message);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var blocked = StorageReservationProbe.TakeAsync(store, unopened, cancel.Token);
        await using var wait = new SqlCommand(
            """
            select 1 from sys.dm_exec_requests r join sys.dm_exec_sessions s on r.session_id=s.session_id
            where s.program_name=@tag and r.blocking_session_id=@holder and r.wait_type='LCK_M_S'
            """, observer);
        wait.Parameters.AddWithValue("@tag", schema);
        wait.Parameters.AddWithValue("@holder", holder.ServerProcessId);
        async Task WaitForAdmissionBlockAsync(Task pending)
        {
            while (await wait.ExecuteScalarAsync(token) is null)
            {
                Assert.False(pending.IsCompleted);
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
            }
        }
        await WaitForAdmissionBlockAsync(blocked);
        cancel.Cancel();
        // SqlClient can surface the server attention acknowledgement as a
        // native cancellation error instead of a cancelled task.
        var aborted = await Record.ExceptionAsync(() => blocked);
        if (aborted is SqlException native)
        {
            Assert.Contains("Operation cancelled by user", native.Message, StringComparison.OrdinalIgnoreCase);
            Assert.All(native.Errors.Cast<SqlError>(), error => Assert.Equal(0, error.Number));
        }
        else
            Assert.IsAssignableFrom<OperationCanceledException>(aborted);

        // The scheduler cancels its read-only recovery scan when admission stops.
        // A blocked scan must surface cancellation even if SqlClient reports attention.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var scan = Assert.IsType<SqlServerWorkflowStore>(store).DiscoverExpiredAsync(10, stop.Token).AsTask();
        await WaitForAdmissionBlockAsync(scan);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);

        // Reopen the same pool before unlocking. The failed caller must not
        // retain an active transaction or leave a partial reservation behind.
        await using (var pooled = new SqlConnection(options.ConnectionString))
        {
            await pooled.OpenAsync(token);
            await using var clean = new SqlCommand("select @@trancount", pooled);
            Assert.Equal(0, await clean.ExecuteScalarAsync(token));
        }
        await transaction.RollbackAsync(token);
        await using var read = new SqlCommand(
            $"select count(*) from [{schema}].orcacore_instance_authority where instance_id=@id", observer);
        read.Parameters.AddWithValue("@id", unopened);
        Assert.Equal(0, await read.ExecuteScalarAsync(token));
        ReadCatalog();
        Assert.True(await StorageReservationProbe.TakeAsync(store, unopened, token));
        Assert.Equal(1, await read.ExecuteScalarAsync(token));

        // Stop unblocked scans at many points. Depending on where the signal lands, SqlClient
        // reports a cancelled task, its own error, or SQL Server's aborted-batch error 3980.
        var cancelled = 0;
        for (var i = 0; i < 400; i++)
        {
            using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var started = Stopwatch.GetTimestamp();
            var interrupted = Assert.IsType<SqlServerWorkflowStore>(store).DiscoverExpiredAsync(10, interrupt.Token).AsTask();
            while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromMicroseconds(i % 80 * 100)) Thread.SpinWait(20);
            interrupt.Cancel();
            if (await Record.ExceptionAsync(() => interrupted) is not { } stopped) continue;
            Assert.IsAssignableFrom<OperationCanceledException>(stopped);
            cancelled++;
        }
        Assert.NotEqual(0, cancelled);
    }
}
