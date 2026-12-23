using System.Text.Json;
using Microsoft.Data.SqlClient;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerNativeFaultTests(SqlServerContainerFixture database, ITestOutputHelper output)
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
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var tag = "p01-" + Guid.NewGuid().ToString("N");
        var connectionString = new SqlConnectionStringBuilder(database.ConnectionString)
            { ApplicationName = tag, Pooling = false }.ConnectionString;
        var documents = new SqlServerStateDocumentStore(connectionString, schema);
        await documents.InitializeAsync(token);
        var writer = new SqlServerWorkflowStore(documents, TimeProvider.System);
        var clock = DagRunCertification.WakeTestTime();
        writer.DagTransactionClock.TestUtcNow = () => clock;
        var governance = new SqlServerResourceGovernanceStore(documents);
        await governance.LoadAsync(ResourceGovernancePartitionId.Create("initialize"), token);
        var observer = new SqlServerWorkflowStore(new(database.ConnectionString, schema), TimeProvider.System);
        observer.DagTransactionClock.TestUtcNow = () => clock;
        var transition = await ProviderNativeFaultCertification.PrepareAsync(domain, writer, governance, () => observer,
            () => new SqlServerResourceGovernanceStore(new(database.ConnectionString, schema)), token);
        async Task<SortedDictionary<string, string[]>> Frame()
        {
            await using var reader = new SqlConnection(database.ConnectionString);
            var frame = await ProviderNativeFaultCertification.FrameAsync(reader, schema, true, token);
            frame.Add("orcacore_worker_turn", await ProviderInitializationFaultCertification.RowsAsync(reader,
                "select convert(bigint,current_value) high_water from sys.sequences where schema_id=schema_id(@schema) and name='orcacore_worker_turn'",
                schema, token));
            return frame;
        }
        var before = await Frame();
        await using var control = new SqlConnection(database.ConnectionString);
        await control.OpenAsync(token);
        async Task<object?> Sql(string sql, CancellationToken? commandToken = null)
        {
            await using var command = new SqlCommand(sql, control);
            return await command.ExecuteScalarAsync(commandToken ?? token);
        }
        var controller = Convert.ToInt32(await Sql("select @@spid"));
        var key = "p01-" + Guid.NewGuid().ToString("N");
        Assert.True(Convert.ToInt32(await Sql($"declare @r int; exec @r=sp_getapplock @Resource='{key}', @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=0; select @r")) >= 0);
        var lockHeld = true;
        var table = domain switch
        {
            "workflow" => "orcacore_stream_events",
            "dag" => "dag_run_operations",
            _ => "orcacore_provider_state"
        };
        var previous = domain switch
        {
            "workflow" => transition.Batch!.ExpectedVersion.Value,
            "dag" => transition.Batch!.ExpectedVersion.Value,
            _ => before[table].Select(s => JsonSerializer.Deserialize<JsonElement>(s))
                .Single(row => row.GetProperty("state_key").GetString() == "resource-governance")
                .GetProperty("state_revision").GetInt64()
        };
        var identity = domain switch
        {
            "workflow" => transition.Batch!.StreamId.InstanceId.Value.ToString("D"),
            "dag" => transition.Batch!.DagRun!.OperationId.ToString("D"),
            _ => "resource-governance"
        };
        var predicate = domain switch
        {
            "workflow" => $"where i.instance_id='{identity}' and i.stream_version={previous + 1}",
            "dag" => $"where i.run_id='{transition.Batch!.StreamId.DagRunId}' and i.operation_id='{identity}' and i.result_version={previous + 1}",
            _ => $"""
                join deleted d on i.state_key=d.state_key
                where i.state_key='{identity}' and d.state_revision={previous} and i.state_revision={previous + 1}
                """
        };
        await Sql($"""
            create trigger [{schema}].[p01_cut] on [{schema}].[{table}] after insert,update as
            begin
              set nocount on;
              if app_name()='{tag}' and exists(select 1 from inserted i {predicate})
              begin
                declare @r int;
                exec @r=sp_getapplock @Resource='{key}', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=60000;
                if @r<0 throw 51001,'native cut lock not acquired',1;
              end
            end
            """);
        Task? pending = null;
        try
        {
            pending = transition.Write();
            int spid;
            long transaction;
            string statement, resource;
            while (true)
            {
                await using var identify = new SqlCommand("""
                    select r.session_id,t.transaction_id,l.resource_description,ib.event_info from sys.dm_exec_requests r
                    join sys.dm_exec_sessions s on s.session_id=r.session_id
                    join sys.dm_tran_session_transactions t on t.session_id=r.session_id
                    join sys.dm_tran_locks l on l.request_session_id=r.session_id
                        and l.resource_type='APPLICATION' and l.request_status='WAIT' and l.request_owner_type='TRANSACTION'
                    cross apply sys.dm_exec_input_buffer(r.session_id,r.request_id) ib
                    where s.program_name=@tag and r.blocking_session_id=@holder and r.wait_type like 'LCK_M_%'
                    """, control);
                identify.Parameters.AddWithValue("tag", tag); identify.Parameters.AddWithValue("holder", controller);
                await using var rows = await identify.ExecuteReaderAsync(token);
                if (await rows.ReadAsync(token))
                {
                    spid = Convert.ToInt32(rows.GetValue(0));
                    transaction = rows.GetInt64(1);
                    resource = rows.GetString(2);
                    statement = rows.GetString(3);
                    Assert.Contains(key[..32], resource, StringComparison.Ordinal);
                    Assert.Contains(table, statement, StringComparison.Ordinal);
                    Assert.False(await rows.ReadAsync(token));
                    break;
                }
                if (pending.IsCompleted) { await pending; throw new InvalidOperationException("Native staged cut was not reached."); }
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
            }
            output.WriteLine($"domain={domain}; writer={spid}; transaction={transaction}; controller={controller}; before={ProviderNativeFaultCertification.Digest(before)}");
            output.WriteLine("P01_STAGE=" + JsonSerializer.Serialize(new
            {
                tag, spid, transaction, controller, table, identity, previous, resource, statement, key
            }));
            await Sql($"kill {spid}"); // One identified session only; never repeat KILL after recycling.
            var failure = await Record.ExceptionAsync(() => pending);
            var nativeFailure = Assert.IsType<SqlException>(failure);
            var nativeError = Assert.Single(nativeFailure.Errors.Cast<SqlError>(), error => error.Number == 596 && error.Class >= 20);
            output.WriteLine(failure!.ToString());
            while (Convert.ToInt32(await Sql($"select count(*) from sys.dm_tran_session_transactions where transaction_id={transaction}")) != 0)
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
            await Sql($"exec sp_releaseapplock @Resource='{key}', @LockOwner='Session'");
            lockHeld = false;
            await Sql($"drop trigger [{schema}].[p01_cut]");
            var aborted = await Frame();
            ProviderNativeFaultCertification.EqualFrame(before, aborted);
            output.WriteLine($"NATIVE_ABORT=SqlServer; exception={nativeFailure.GetType().FullName}; state={nativeError.Number}/{nativeError.Class}; cause=server-kill; rollbackComplete=true; sampledAbort={ProviderNativeFaultCertification.Digest(aborted)}");
            await transition.Write();
            var firstRetry = await Frame();
            ProviderNativeFaultFrameAssertions.Positive(domain, transition, before, firstRetry, true);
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
            async Task Oracle() { ProviderNativeFaultFrameAssertions.Positive(domain, transition, before, await Frame(), true); await transition.Verify(); }
            async Task JsonControl(string target, string predicateSql, string component, string member,
                Action<System.Text.Json.Nodes.JsonObject> change)
            {
                var original = (string)(await Sql($"select payload_json from [{schema}].[{target}] where {predicateSql}"))!;
                var altered = System.Text.Json.Nodes.JsonNode.Parse(original)!.AsObject();
                change(altered);
                async Task Set(string text)
                {
                    await using var command = new SqlCommand($"update [{schema}].[{target}] set payload_json=@payload where {predicateSql}", control);
                    command.Parameters.AddWithValue("payload", text);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
                }
                await ProviderNativeFaultFrameAssertions.CommittedControlAsync(component, Frame,
                    () => Set(altered.ToJsonString()), () => Set(original), Oracle, output.WriteLine, true, member);
            }
            if (domain == "workflow")
            {
                const string records = "orcacore_workflow_records";
                await JsonControl(records, $"family='summary' and instance_id='{identity}'", records, "ErrorSummary",
                    row => row["errorSummary"] = "oracle-projection");
                var outbox = transition.Batch!.OutboxRecords.Single().OutboxRecordId.Value;
                await JsonControl(records, $"family='outbox' and record_id='{outbox:D}'", records, "Payload",
                    row => row["write"]!["payload"] = Convert.ToBase64String("oracle-outbox"u8.ToArray()));
            }
            else if (domain == "dag")
            {
                var id = transition.Batch!.DagRun!.OperationId;
                await using var read = new SqlCommand($"select receipt_payload from [{schema}].[dag_run_operations] where operation_id=@id", control);
                read.Parameters.AddWithValue("id", id); var original = (byte[])(await read.ExecuteScalarAsync(token))!;
                async Task Set(byte[] bytes)
                {
                    await using var update = new SqlCommand($"update [{schema}].[dag_run_operations] set receipt_payload=@bytes where operation_id=@id", control);
                    update.Parameters.AddWithValue("id", id); update.Parameters.AddWithValue("bytes", bytes); Assert.Equal(1, await update.ExecuteNonQueryAsync(token));
                }
                var receipt = System.Text.Json.Nodes.JsonNode.Parse(original)!;
                receipt["resultVersion"] = 9;
                await ProviderNativeFaultFrameAssertions.CommittedControlAsync("dag_run_operations", Frame,
                    () => Set(System.Text.Encoding.UTF8.GetBytes(receipt.ToJsonString())), () => Set(original), Oracle, output.WriteLine, true, "resultVersion");
            }
            else await JsonControl("orcacore_provider_state", "state_key='resource-governance'",
                "doc:resource-governance:streams", "checksum", doc =>
            {
                var record = doc["streams"]!.AsArray().Single(n => n!["partitionId"]!.GetValue<string>() == "native-target")!["records"]![1]!;
                var bytes = "oracle-governance"u8.ToArray();
                record["payload"] = Convert.ToBase64String(bytes);
                record["checksum"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            });
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                if (lockHeld) await Sql($"exec sp_releaseapplock @Resource='{key}', @LockOwner='Session'", cleanup.Token);
            }
            finally
            {
                await Sql($"drop trigger if exists [{schema}].[p01_cut]", cleanup.Token);
                if (pending is not null) { try { await pending.WaitAsync(cleanup.Token); } catch (SqlException) { } }
            }
        }
    }
}
