using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlNativeFaultTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("workflow")]
    [InlineData("dag")]
    [InlineData("governance")]
    public async Task NativeAbortAfterStaging_PreservesFullFrame_ThenRetries(string domain)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("orcacore").WithUsername("orcacore").WithPassword("orcacore").Build();
        await database.StartAsync(token);
        var tag = "p01-" + Guid.NewGuid().ToString("N");
        var connectionString = new NpgsqlConnectionStringBuilder(database.GetConnectionString())
            { ApplicationName = tag, Pooling = false }.ConnectionString;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        ProviderCommitBatch? selectedBatch = null;
        var options = new PostgreSqlWorkflowStoreOptions { BeforeCommitAsync = async (context, _) =>
        {
            if (!armed || domain != "workflow") return;
            Assert.Equal(selectedBatch!.StreamId, context.StreamId);
            Assert.Equal(0, context.ExpectedVersion.Value);
            Assert.Equal(3, context.NewVersion.Value);
            Assert.Equal(3, context.EventCount);
            Assert.Equal(1, context.InboxOperationCount);
            Assert.Equal(1, context.OutboxRecordCount);
            Assert.Equal(1, context.ProjectionOperationCount);
            Assert.Equal(1, context.TimerScheduleCount);
            reached.TrySetResult();
            await release.Task.WaitAsync(token);
        }};
        await using var writer = new PostgreSqlWorkflowStore(connectionString, options: options);
        await writer.InitializeAsync(token);
        var clock = DagRunCertification.WakeTestTime();
        writer.DagTransactionClock.TestUtcNow = () => clock;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var governance = new PostgreSqlResourceGovernanceStore(dataSource);
        await governance.LoadAsync(ResourceGovernancePartitionId.Create("initialize"), token);
        await using var observer = new PostgreSqlWorkflowStore(database.GetConnectionString());
        observer.DagTransactionClock.TestUtcNow = () => clock;
        var transition = await ProviderNativeFaultCertification.PrepareAsync(domain, writer, governance, () => observer,
            () => new PostgreSqlResourceGovernanceStore(dataSource), token);
        selectedBatch = transition.Batch;
        async Task<SortedDictionary<string, string[]>> Frame()
        {
            await using var reader = new NpgsqlConnection(database.GetConnectionString());
            return await ProviderNativeFaultCertification.FrameAsync(reader, "public", false, token);
        }
        var before = await Frame();
        await using var control = new NpgsqlConnection(database.GetConnectionString());
        await control.OpenAsync(token);
        var key = Random.Shared.Next(1, int.MaxValue);
        async Task<object?> Sql(string sql, CancellationToken? commandToken = null)
        {
            await using var command = new NpgsqlCommand(sql, control);
            command.Parameters.AddWithValue("tag", tag); command.Parameters.AddWithValue("key", key);
            return await command.ExecuteScalarAsync(commandToken ?? token);
        }
        if (domain != "workflow")
        {
            await Sql("select pg_advisory_lock(@key)");
            var table = domain == "dag" ? "orcacore_outbox" : "orcacore_resource_governance_streams";
            var filter = domain == "dag"
                ? $"new.dag_run_owner='{transition.Subscription!.RunId}'::uuid and new.recipient_host_id='{transition.Subscription.RecipientHostId}'::uuid and new.dag_run_subscription_id='{transition.Subscription.SubscriptionId}'::uuid and new.observer_version=2"
                : "new.partition_id='native-target' and new.version=3";
            await Sql($"""
                create function p01_cut() returns trigger language plpgsql as $$ begin
                  if current_setting('application_name')='{tag}' and {filter} then
                    perform pg_advisory_xact_lock({key});
                  end if; return new; end $$;
                create trigger p01_cut after insert or update on {table} for each row execute function p01_cut();
                """);
        }
        Task? pending = null;
        try
        {
            armed = true;
            pending = transition.Write();
            if (domain == "workflow") await reached.Task.WaitAsync(token);
            int pid;
            string xid;
            while (true)
            {
                await using var identify = new NpgsqlCommand("""
                    select pid,backend_xid::text from pg_stat_activity
                    where application_name=@tag and backend_xid is not null
                    and (case when @managed then state='idle in transaction'
                         else @controller=any(pg_blocking_pids(pid)) and wait_event_type='Lock' end)
                    """, control);
                identify.Parameters.AddWithValue("tag", tag);
                identify.Parameters.AddWithValue("managed", domain == "workflow");
                identify.Parameters.AddWithValue("controller", control.ProcessID);
                await using var rows = await identify.ExecuteReaderAsync(token);
                if (await rows.ReadAsync(token)) { pid = rows.GetInt32(0); xid = rows.GetString(1); Assert.False(await rows.ReadAsync(token)); break; }
                if (pending.IsCompleted) { await pending; throw new InvalidOperationException("Native staged cut was not reached."); }
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
            }
            output.WriteLine($"domain={domain}; writer={pid}; transaction={xid}; controller={control.ProcessID}; before={ProviderNativeFaultCertification.Digest(before)}");
            Assert.Equal(true, await Sql($"select pg_terminate_backend({pid},5000)"));
            Assert.Equal(false, await Sql($"select exists(select 1 from pg_stat_activity where pid={pid})"));
            release.TrySetResult(); // The real CommitAsync must observe the dead backend.
            var failure = Assert.IsAssignableFrom<NpgsqlException>(await Record.ExceptionAsync(() => pending));
            if (domain != "workflow") Assert.Equal(PostgresErrorCodes.AdminShutdown, Assert.IsType<PostgresException>(failure).SqlState);
            var cause = "server-administrative-shutdown";
            if (failure is not PostgresException)
            {
                Exception? transport = failure.InnerException;
                while (transport is not null && transport is not (IOException or System.Net.Sockets.SocketException)) transport = transport.InnerException;
                Assert.NotNull(transport);
                cause = transport.GetType().FullName!;
            }
            output.WriteLine(failure!.ToString());
            armed = false;
            if (domain != "workflow") { await Sql("select pg_advisory_unlock(@key)"); await Sql("drop trigger p01_cut on " + (domain == "dag" ? "orcacore_outbox" : "orcacore_resource_governance_streams") + "; drop function p01_cut()"); }
            var aborted = await Frame();
            ProviderNativeFaultCertification.EqualFrame(before, aborted);
            output.WriteLine($"NATIVE_ABORT=PostgreSql; exception={failure.GetType().FullName}; state={(failure as PostgresException)?.SqlState ?? "connection-loss"}; cause={cause}; rollbackComplete=true; sampledAbort={ProviderNativeFaultCertification.Digest(aborted)}");
            await transition.Write();
            var firstRetry = await Frame();
            ProviderNativeFaultFrameAssertions.Positive(domain, transition, before, firstRetry, false);
            await transition.Verify();
            if (domain == "dag") await transition.Write();
            var after = await Frame();
            Assert.NotEqual(ProviderNativeFaultCertification.Digest(before), ProviderNativeFaultCertification.Digest(after));
            output.WriteLine($"retry={ProviderNativeFaultCertification.Digest(after)}; tables={string.Join(',', after.Select(p => p.Key + ':' + p.Value.Length))}");
            if (domain == "dag") ProviderNativeFaultCertification.EqualFrame(firstRetry, after);
            output.WriteLine("FRAME_BEFORE=" + System.Text.Json.JsonSerializer.Serialize(before));
            output.WriteLine("FRAME_ABORT=" + System.Text.Json.JsonSerializer.Serialize(aborted));
            output.WriteLine("FRAME_RETRY=" + System.Text.Json.JsonSerializer.Serialize(firstRetry));
            if (domain == "dag") output.WriteLine("FRAME_REPLAY=" + System.Text.Json.JsonSerializer.Serialize(after));
            async Task Oracle() { ProviderNativeFaultFrameAssertions.Positive(domain, transition, before, await Frame(), false); await transition.Verify(); }
            async Task Control(string table, string keyColumn, object id, string column, object replacement, object? second = null)
            {
                await using var read = new NpgsqlCommand($"select {column}" + (second is null ? "" : ",checksum") + $" from {table} where {keyColumn}=@id", control);
                read.Parameters.AddWithValue("id", id);
                object old; object? checksum = null;
                await using (var row = await read.ExecuteReaderAsync(token))
                { Assert.True(await row.ReadAsync(token)); old = row.IsDBNull(0) ? DBNull.Value : row.GetValue(0); if (second is not null) checksum = row.GetValue(1); Assert.False(await row.ReadAsync(token)); }
                async Task Set(object value, object? digest)
                {
                    await using var command = new NpgsqlCommand($"update {table} set {column}=@value" + (second is null ? "" : ",checksum=@checksum") + $" where {keyColumn}=@id", control);
                    command.Parameters.AddWithValue("id", id);
                    command.Parameters.AddWithValue("value", value is DBNull ? NpgsqlTypes.NpgsqlDbType.Text : value is byte[] ? NpgsqlTypes.NpgsqlDbType.Bytea : NpgsqlTypes.NpgsqlDbType.Text, value);
                    if (second is not null) command.Parameters.AddWithValue("checksum", digest!);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                }
                await ProviderNativeFaultFrameAssertions.CommittedControlAsync(table, Frame,
                    () => Set(replacement, second), () => Set(old, checksum), Oracle, output.WriteLine, false,
                    column == "error_summary" ? "ErrorSummary" : column == "receipt_payload" ? "resultVersion" : column == "payload" && second is not null ? "checksum" : "Payload");
            }
            if (domain == "workflow")
            {
                await Control("orcacore_instance_projections", "instance_id", transition.Batch!.StreamId.InstanceId.Value, "error_summary", "oracle-projection");
                await Control("orcacore_outbox", "outbox_record_id", transition.Batch.OutboxRecords.Single().OutboxRecordId.Value, "payload", "oracle-outbox"u8.ToArray());
            }
            else if (domain == "dag")
            {
                var original = System.Text.Json.JsonDocument.Parse(firstRetry["dag_run_operations"].Single(s => s.Contains(transition.Batch!.DagRun!.OperationId.ToString(), StringComparison.Ordinal)));
                var receipt = System.Text.Json.Nodes.JsonNode.Parse(original.RootElement.GetProperty("receipt_payload").GetBytesFromBase64())!;
                receipt["resultVersion"] = 9;
                await Control("dag_run_operations", "operation_id", transition.Batch!.DagRun!.OperationId, "receipt_payload", System.Text.Encoding.UTF8.GetBytes(receipt.ToJsonString()));
            }
            else
            {
                // The selected sequence is unique in this fixture; retain a valid checksum so typed comparison sees different intent.
                var bytes = "oracle-governance"u8.ToArray();
                await Control("orcacore_resource_governance_records", "sequence", 2L, "payload", bytes,
                    Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
            }
        }
        finally
        {
            release.TrySetResult();
            armed = false;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await Sql("select pg_advisory_unlock_all()", cleanup.Token); }
            finally
            {
                if (domain != "workflow") await Sql("drop trigger if exists p01_cut on " + (domain == "dag" ? "orcacore_outbox" : "orcacore_resource_governance_streams") + "; drop function if exists p01_cut()", cleanup.Token);
                if (pending is not null) { try { await pending.WaitAsync(cleanup.Token); } catch (NpgsqlException) { } }
            }
        }
    }
}
