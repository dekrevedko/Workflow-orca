using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerSchemaTests(SqlServerContainerFixture database)
{
    private const string PriorDigest = "ef7eaa4f46504502d892b21d9a4cade29f388cbb19f8c50a4e76791a64cb6e54";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnExternallyReservedEmptyNamespace_CreatesOnlyOneStore()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName() + "]'Store";
        var name = SqlServerSchema.QuoteSchema(schema);
        await Execute($"create schema {name}");
        await database.CreateDocumentsAsync(schema);
        var store = await Scalar<Guid>($"select incarnation from {name}.orcacore_activation");
        await database.CreateDocumentsAsync(schema.ToUpperInvariant());
        Assert.NotEqual(Guid.Empty, store);
        Assert.Equal(store, await Scalar<Guid>($"select incarnation from {name}.orcacore_execution_store"));
        Assert.Equal(0L, await Scalar<long>($"select high_water from {name}.orcacore_acceptance"));
        var digest = await Scalar<string>($"select content_digest from {name}.orcacore_migrations");
        Assert.NotEqual(PriorDigest, digest);
        Assert.Equal(Assert.Single(EmbeddedSqlServerMigrations.Load()).ContentDigest, digest);
        Assert.Equal(0, await Scalar<int>($"select count(*) from {name}.orcacore_provider_state"));
        var oldWrite = await Assert.ThrowsAsync<SqlException>(() => Execute(
            $"insert {name}.orcacore_provider_state values(N'workflow',0,2,N'{{}}',sysdatetimeoffset())"));
        Assert.Equal(547, oldWrite.Number);
    }

    [Fact]
    public async Task ExistingStore_CanStartDuringUnrelatedFirstCreation()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var owner = new SqlServerSchema(database.ConnectionString, schema);
        var incarnation = await owner.InitializeAsync(Token);
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(Token);
        await SqlServerSchema.AcquireTransactionLockAsync(connection, transaction, SqlServerSchema.BootstrapLock, Token);
        Assert.Equal(incarnation, await new SqlServerSchema(database.ConnectionString, schema.ToUpperInvariant()).InitializeAsync(Token));
    }

    [Fact]
    public async Task HostedStartup_BindsAllPortsBeforeTheFirstOperation()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var options = new SqlServerDurableProviderOptions(database.ConnectionString, schema);
        ServiceProvider Build() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(options).BuildServiceProvider();
        await using var stale = Build();
        await stale.GetRequiredService<IHostedService>().StartAsync(Token);

        // No port has been resolved yet. The sole observation of the old identity was hosted startup.
        await Execute(SqlServerContainerFixture.RotateRestoredStore(schema));
        var authority = (SqlServerWorkflowStore)stale.GetRequiredService<IWorkflowEventStore>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.UtcNowAsync(Token).AsTask());
        Assert.Throws<InvalidOperationException>(() => ContractCatalogCertification.ReadProbe(stale));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await stale.GetRequiredService<IResourcePoolStore>().ListPoolsAsync(Token));

        await using var fresh = Build();
        await fresh.GetRequiredService<IHostedService>().StartAsync(Token);
        await ((SqlServerWorkflowStore)fresh.GetRequiredService<IWorkflowEventStore>()).UtcNowAsync(Token);
        Assert.Null(ContractCatalogCertification.ReadProbe(fresh));
        Assert.Empty(await fresh.GetRequiredService<IResourcePoolStore>().ListPoolsAsync(Token));
    }

    [Fact]
    [Trait("AC", "AC-695")]
    public async Task RecognizedPredecessorJournal_CannotBootstrapOverExistingData()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        await Execute($"create schema [{schema}]");
        await Execute($"""
            create table [{schema}].orcacore_migrations(migration_id nvarchar(200), content_digest char(64));
            insert [{schema}].orcacore_migrations values ('001_initial','{PriorDigest}');
            create table [{schema}].orcacore_provider_state(state_key nvarchar(128), payload_json nvarchar(max));
            insert [{schema}].orcacore_provider_state values ('workflow',N'prior bytes  ');
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.CreateDocumentsAsync(schema));
        Assert.Equal(PriorDigest, await Scalar<string>($"select content_digest from [{schema}].orcacore_migrations"));
        Assert.Equal("prior bytes  ", await Scalar<string>($"select payload_json from [{schema}].orcacore_provider_state"));
        Assert.Equal(2, await Scalar<int>($"select count(*) from sys.tables where schema_id=schema_id(N'{schema}')"));
    }

    [Fact]
    public async Task OfflineImport_HasNoUsableMarkerAndCannotBeOverwritten()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var owner = new SqlServerSchema(database.ConnectionString, schema);
        var source = Guid.NewGuid();
        var digest = System.Security.Cryptography.SHA256.HashData(source.ToByteArray());
        await owner.CreateImportAsync(source, digest, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.CreateDocumentsAsync(schema));
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.CreateImportAsync(Guid.NewGuid(), digest, Token));
        var target = await Scalar<Guid>($"""
            select incarnation from [{schema}].orcacore_activation
            where source_incarnation='{source:D}' and source_digest=0x{Convert.ToHexString(digest)}
                and seal is null and reconciliation_digest is null
            """);
        Assert.NotEqual(source, target);
        Assert.NotEqual(Guid.Empty, target);
    }

    [Fact]
    public async Task OutboxSelectionCoordinates_RequireExactNativePayloadEvenForLongLanes()
    {
        var store = await database.CreateDocumentsAsync();
        var table = $"[{store.Schema}].orcacore_workflow_records";
        var instance = Guid.NewGuid();
        var record = Guid.NewGuid();
        var lane = new string('x', 4000) + "A ";
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            instanceId = instance, state = 0, workerTurn = 7, claimedUntil = (DateTimeOffset?)null,
            write = new { outboxRecordId = record, kind = lane }
        });
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var insert = new SqlCommand($"""
            insert {table} (family,key_digest,key_text,instance_id,record_id,state,lane,worker_turn,payload_json)
            values ('outbox',hashbytes('SHA2_256',@key),@key,@instance,@record,0,@lane,7,@payload)
            """, connection);
        insert.Parameters.AddWithValue("@key", record.ToString("D"));
        insert.Parameters.AddWithValue("@instance", instance);
        insert.Parameters.AddWithValue("@record", record);
        insert.Parameters.AddWithValue("@lane", lane);
        insert.Parameters.AddWithValue("@payload", payload);
        Assert.Equal(1, await insert.ExecuteNonQueryAsync(Token));

        string[] changes =
        [
            "instance_id=null", "instance_id=newid()", "record_id=null", "record_id=newid()", "state=null", "state=1",
            "lane=null", "lane=rtrim(lane)", "lane=stuff(lane,4001,1,N'a')", "worker_turn=null", "worker_turn=8",
            "claimed_until=sysdatetimeoffset()", "payload_json=json_modify(payload_json,'$.claimedUntil',null)",
            "payload_json=json_modify(payload_json,'$.claimedUntil','invalid')",
            "payload_json=json_modify(payload_json,'$.workerTurn','invalid')",
            "payload_json=json_modify(payload_json,'$.instanceId','invalid')",
            "payload_json=json_modify(payload_json,'$.write.outboxRecordId',null)",
            "payload_json=json_modify(payload_json,'$.write.kind',null)",
            "payload_json=json_modify(payload_json,'$.state',null)"
        ];
        foreach (var change in changes)
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => Execute($"update {table} set {change}"));
            Assert.Equal(547, error.Number);
            Assert.Contains("ck_orcacore_work_coordinates", error.Message, StringComparison.Ordinal);
        }
        const string until = "2026-07-02T12:34:56.1234567+00:00";
        await Execute($"""
            update {table} set claimed_until='{until}',payload_json=json_modify(payload_json,'$.claimedUntil','{until}')
            """);
        var stale = await Assert.ThrowsAsync<SqlException>(() => Execute($"update {table} set claimed_until=null"));
        Assert.Equal(547, stale.Number);
    }

    [Theory]
    [InlineData("alter table $.orcacore_workflow_records nocheck constraint ck_orcacore_work_coordinates")]
    [InlineData("drop index ix_orcacore_records_membership on $.orcacore_workflow_records")]
    [InlineData("alter table $.orcacore_workflow_records nocheck constraint ck_orcacore_record_identity")]
    [InlineData("alter table $.orcacore_stream_events nocheck constraint fk_orcacore_stream_events_head; " +
                "alter table $.orcacore_stream_events check constraint fk_orcacore_stream_events_head")]
    [InlineData("alter table $.orcacore_workflow_records drop constraint ck_orcacore_record_payload; " +
                "alter table $.orcacore_workflow_records add constraint ck_orcacore_record_payload check (1=1)")]
    [InlineData("alter index ix_orcacore_records_lane on $.orcacore_workflow_records disable")]
    [InlineData("drop index ix_orcacore_records_worker on $.orcacore_workflow_records")]
    [InlineData("alter sequence $.orcacore_worker_turn increment by 2")]
    [InlineData("alter table $.orcacore_subscription_members add unexpected bit null")]
    [InlineData("delete $.orcacore_acceptance")]
    [InlineData("drop table $.orcacore_activation")]
    public async Task NativeShapeDrift_IsRejectedWithAnIntactJournal(string damage)
    {
        var store = await database.CreateDocumentsAsync();
        await Execute(damage.Replace("$", "[" + store.Schema + "]", StringComparison.Ordinal));
        var failure = await Assert.ThrowsAsync<SqlException>(() => database.CreateDocumentsAsync(store.Schema));
        Assert.Equal(51000, failure.Number);
    }

    [Theory]
    [InlineData("update $.orcacore_execution_store set incarnation=newid()")]
    [InlineData("delete $.orcacore_activation")]
    [InlineData("update $.orcacore_activation set seal=0x00")]
    [InlineData("update $.orcacore_activation set shape_digest=0x00")]
    [InlineData("delete $.orcacore_migrations")]
    [InlineData("insert $.orcacore_migrations values(N'extra',replicate('a',64),sysdatetimeoffset())")]
    public async Task MissingOrInvalidActivation_IsNeverRecreated(string damage)
    {
        var store = await database.CreateDocumentsAsync();
        await Execute(damage.Replace("$", "[" + store.Schema + "]", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.CreateDocumentsAsync(store.Schema));
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.CreateDocumentsAsync(store.Schema));
    }

    [Fact]
    public async Task AnotherStoresValidMarkerAndIncarnation_CannotAuthorizeThisSchema()
    {
        var source = await database.CreateDocumentsAsync();
        var target = await database.CreateDocumentsAsync();
        await Execute($"""
            delete [{target.Schema}].orcacore_activation;
            insert [{target.Schema}].orcacore_activation select * from [{source.Schema}].orcacore_activation;
            update [{target.Schema}].orcacore_execution_store
                set incarnation=(select incarnation from [{source.Schema}].orcacore_execution_store);
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.CreateDocumentsAsync(target.Schema));
        await database.CreateDocumentsAsync(source.Schema);
    }

    private async Task Execute(string sql)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Token);
    }

    private async Task<T> Scalar<T>(string sql)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand(sql, connection);
        return Assert.IsType<T>(await command.ExecuteScalarAsync(Token));
    }
}
