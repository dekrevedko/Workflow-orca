using System.Diagnostics;
using System.Globalization;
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
    // SqlClient may send this acknowledgement as an InvalidOperationException before
    // the server sees the query. Exercise that path even if the live command returns a cancelled task.
    [Theory]
    [Trait("AC", "AC-698")]
    [InlineData("fr-FR", "Opération annulée par l'utilisateur.")]
    [InlineData("en-US", "Operation cancelled by user.")]
    public void RecognizesOnlyCancellationAcknowledgements(string culture, string acknowledgement)
    {
        var prior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.True(SqlServerWorkflowStore.IsCancellation(new InvalidOperationException(acknowledgement)));
            Assert.False(SqlServerWorkflowStore.IsCancellation(new InvalidOperationException("Connection is closed.")));
            Assert.False(SqlServerWorkflowStore.IsCancellation(new TimeoutException(acknowledgement)));
        }
        finally
        {
            CultureInfo.CurrentUICulture = prior;
        }
    }

    [Theory]
    [Trait("AC", "AC-698")]
    [InlineData(false, "en-US")]
    [InlineData(false, "fr-FR")]
    [InlineData(true, "en-US")]
    [InlineData(true, "fr-FR")]
    public async Task BlockedRecoveryHonorsCancellationAcrossCultures(bool eligible, string culture)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var options = new SqlConnectionStringBuilder(database.ConnectionString)
            { ApplicationName = schema, MaxPoolSize = 1, ConnectTimeout = 5 };
        await using var root = new ServiceCollection()
            .AddOrcaCoreSqlServerDurableProvider(new(options.ConnectionString, schema)).BuildServiceProvider();
        var discover = RecoveryScanProbe.Create(root, eligible);
        Assert.Empty(await discover(token));
        await using var holder = new SqlConnection(database.ConnectionString);
        await using var observer = new SqlConnection(database.ConnectionString);
        await holder.OpenAsync(token);
        await observer.OpenAsync(token);
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync(token);
        await LockAdmissionAsync(holder, transaction, schema, token);

        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var scan = discover(stop.Token);
        await WaitForAdmissionBlockAsync(scan, observer, holder, schema, token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
        await transaction.RollbackAsync(token);
        Assert.Empty(await discover(token));
    }

    private static async Task LockAdmissionAsync(SqlConnection holder, SqlTransaction transaction,
        string schema, CancellationToken token)
    {
        await using var lookup = new SqlCommand("select object_id(@table, N'U')", holder, transaction);
        lookup.Parameters.AddWithValue("@table", $"[{schema}].orcacore_execution_store");
        var physical = Assert.IsType<int>(await lookup.ExecuteScalarAsync(token));
        await SqlServerSchema.AcquireTransactionLockAsync(holder, transaction,
            $"orcacore:{physical}:admission:store", token);
    }

    private static async Task WaitForAdmissionBlockAsync(Task pending, SqlConnection observer,
        SqlConnection holder, string schema, CancellationToken token)
    {
        await using var wait = new SqlCommand(
            """
            select 1 from sys.dm_exec_requests r join sys.dm_exec_sessions s on r.session_id=s.session_id
            where s.program_name=@tag and r.blocking_session_id=@holder and r.wait_type='LCK_M_S'
            """, observer);
        wait.Parameters.AddWithValue("@tag", schema);
        wait.Parameters.AddWithValue("@holder", holder.ServerProcessId);
        while (await wait.ExecuteScalarAsync(token) is null)
        {
            Assert.False(pending.IsCompleted);
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
        }
    }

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
        await LockAdmissionAsync(holder, transaction, schema, token);

        var failure = Assert.Throws<SqlException>(ReadCatalog);
        Assert.Equal(51000, failure.Number);
        Assert.False(SqlServerWorkflowStore.IsCancellation(failure));
        Assert.Contains("admission", failure.Message);
        Assert.Contains("result -1", failure.Message);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var blocked = StorageReservationProbe.TakeAsync(store, unopened, cancel.Token);
        await WaitForAdmissionBlockAsync(blocked, observer, holder, schema, token);
        cancel.Cancel();
        // SqlClient can surface the server attention acknowledgement as a
        // native cancellation error instead of a cancelled task.
        var aborted = await Record.ExceptionAsync(() => blocked);
        if (aborted is SqlException native)
        {
            Assert.True(SqlServerWorkflowStore.IsCancellation(native));
            Assert.All(native.Errors.Cast<SqlError>(), error => Assert.Equal(0, error.Number));
        }
        else
            Assert.IsAssignableFrom<OperationCanceledException>(aborted);

        // A blocked scan must surface cancellation even if SqlClient reports attention.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var scan = Assert.IsType<SqlServerWorkflowStore>(store).DiscoverExpiredAsync(10, stop.Token).AsTask();
        await WaitForAdmissionBlockAsync(scan, observer, holder, schema, token);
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

        // A writer holds its authority row before it deletes its resource wait. A scan must not
        // wait for that row while it holds the wait or an authority another writer will save.
        // The skipped authority must not look missing, so the live wait stays.
        Guid parked = Guid.NewGuid(), queued = Guid.NewGuid();
        await using var writing = (SqlTransaction)await holder.BeginTransactionAsync(token);
        async Task<int> WriteAsync(string sql, SqlConnection on, SqlTransaction? within)
        {
            await using var command = new SqlCommand(sql, on, within);
            command.Parameters.AddWithValue("@id", parked);
            command.Parameters.AddWithValue("@wait", queued);
            command.Parameters.AddWithValue("@payload", "{\"OrdinaryWaits\":{\"" + queued + "\":0}}");
            return await command.ExecuteNonQueryAsync(token);
        }
        Assert.Equal(2, await WriteAsync($"""
            insert into [{schema}].orcacore_instance_authority(instance_id,payload)
            values (@id,@payload);
            insert into [{schema}].orcacore_ordinary_waits(wait_id,instance_id,resource_key,class_key,queue_seq,due_at)
            values (@wait,@id,0x01,0x02,1,'2000-01-01');
            """, observer, null));
        Assert.Equal(1, await WriteAsync(
            $"update [{schema}].orcacore_instance_authority set payload=null where instance_id=@id", holder, writing));
        Assert.DoesNotContain(parked, await Assert.IsType<SqlServerWorkflowStore>(store).DiscoverExpiredAsync(10, token));
        var remove = $"delete from [{schema}].orcacore_ordinary_waits where instance_id=@id and wait_id=@wait";
        Assert.Equal(1, await WriteAsync(remove, holder, writing));
        await writing.CommitAsync(token);

        // A wait without any authority row is still cleared.
        parked = Guid.NewGuid();
        Assert.Equal(1, await WriteAsync($"""
            insert into [{schema}].orcacore_ordinary_waits(wait_id,instance_id,resource_key,class_key,queue_seq,due_at)
            values (@wait,@id,0x01,0x02,1,'2000-01-01');
            """, observer, null));
        await Assert.IsType<SqlServerWorkflowStore>(store).DiscoverExpiredAsync(10, token);
        Assert.Equal(0, await WriteAsync(remove, observer, null));

        // A recheck locks its authority, rewrites its wait and only then saves the authority.
        // Neither recovery scan may read that authority while it waits for the wait.
        parked = Guid.NewGuid();
        queued = Guid.NewGuid();
        var scans = await RecoveryScanProbe.PrepareAsync(root, parked, token);
        Assert.Equal(2, await WriteAsync($"""
            update [{schema}].orcacore_instance_authority
            set payload=json_modify(payload,'$.OrdinaryWaits',json_query(@payload,'$.OrdinaryWaits'))
            where instance_id=@id;
            insert into [{schema}].orcacore_ordinary_waits(wait_id,instance_id,resource_key,class_key,queue_seq,due_at)
            values (@wait,@id,0x01,0x02,1,'2000-01-01');
            """, observer, null));
        foreach (var discover in scans)
        {
            await using var recheck = (SqlTransaction)await holder.BeginTransactionAsync(token);
            await using (var claim = new SqlCommand($"select payload from [{schema}].orcacore_instance_authority " +
                "with (updlock,holdlock,forceseek) where instance_id=@id", holder, recheck))
            {
                claim.Parameters.AddWithValue("@id", parked);
                Assert.IsType<string>(await claim.ExecuteScalarAsync(token));
            }
            Assert.Equal(1, await WriteAsync(
                $"update [{schema}].orcacore_ordinary_waits set due_at=dateadd(day,1,due_at) where wait_id=@wait", holder, recheck));
            Assert.DoesNotContain(parked, await discover());
            Assert.Equal(1, await WriteAsync(
                $"update [{schema}].orcacore_instance_authority set payload=payload where instance_id=@id", holder, recheck));
            await recheck.CommitAsync(token);
            Assert.Contains(parked, await discover());
        }
    }
}
