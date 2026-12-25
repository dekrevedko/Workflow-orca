using System.Data.SqlTypes;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

public sealed class SqlServerOutboxTargetStore(SqlServerContainerFixture database) : DatabaseOutboxTargetStore
{
    public string Schema { get; } = SqlServerContainerFixture.CreateSchemaName();

    public string ConnectionString => database.ConnectionString;

    protected override IServiceCollection Services() =>
        new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(ConnectionString, Schema));

    public override Task<string> EvidenceAsync(CancellationToken token) =>
        RowsAsync("family in ('outbox','episode','receipt','audit')", Guid.Empty, token);

    public override Task<string> OtherRowsAsync(Guid outboxRecordId, CancellationToken token) =>
        RowsAsync("family = 'outbox' and record_id <> @id", outboxRecordId, token);

    private async Task<string> RowsAsync(string filter, Guid id, CancellationToken token)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand($"""
            select * from [{Schema}].orcacore_workflow_records where {filter}
            order by ordinal for json path, include_null_values
            """, connection);
        command.Parameters.AddWithValue("@id", id);
        await using var reader = await command.ExecuteReaderAsync(token);
        var text = new StringBuilder();
        while (await reader.ReadAsync(token)) text.Append(reader.GetString(0));
        Assert.NotEqual(0, text.Length);
        return text.ToString();
    }

    public async Task<object?> ExecuteAsync(string sql, CancellationToken token, params (string, object)[] parameters)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand(sql.Replace("{records}", $"[{Schema}].orcacore_workflow_records"), connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync(token);
    }

    public override async Task<string> RawAsync(Guid outboxRecordId, CancellationToken token) =>
        Assert.IsType<string>(await ExecuteAsync("""
            select (select * from {records} where family = 'outbox' and key_digest = hashbytes('SHA2_256', @key)
                for json path, include_null_values)
            """, token, ("@key", outboxRecordId.ToString("D"))));

    public override async Task<IReadOnlyList<OutboxFinding>> InventoryAsync(CancellationToken token)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        var query = DocumentedQuery("SQL Server");
        Assert.Contains("[orcacore].", query, StringComparison.Ordinal);
        await using var command = new SqlCommand(query.Replace("[orcacore].", $"[{Schema}]."), connection);
        await using var reader = await command.ExecuteReaderAsync(token);
        Assert.DoesNotContain("payload_json", (await reader.GetColumnSchemaAsync(token)).Select(c => c.ColumnName));
        var found = new List<OutboxFinding>();
        while (await reader.ReadAsync(token))
            found.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetInt64(4), reader.GetString(5)));
        return found;
    }

    // The payload is authoritative and the state column repeats it, exactly as the earlier provider wrote them.
    public override async Task PlantAsync(Guid outboxRecordId, int state, CancellationToken token) =>
        Assert.Equal(1, await ExecuteAsync("""
            update {records} set state = @state, payload_json = json_modify(payload_json, '$.state', @state)
            where family = 'outbox' and key_digest = hashbytes('SHA2_256', @key); select @@rowcount
            """, token, ("@key", outboxRecordId.ToString("D")), ("@state", state)));

    public override int ComparePruneOrder(Guid left, Guid right) => new SqlGuid(left).CompareTo(new SqlGuid(right));

    public override async Task<DateTimeOffset> NowAsync(CancellationToken token)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("select todatetimeoffset(sysutcdatetime(), '+00:00')", connection);
        return (DateTimeOffset)(await command.ExecuteScalarAsync(token))!;
    }

    public override async Task<OutboxRowLock> LockAsync(Guid outboxRecordId, CancellationToken token)
    {
        var holder = new RowLock(new SqlConnection(ConnectionString), Schema);
        await holder.TakeAsync(outboxRecordId, token);
        return holder;
    }

    private sealed class RowLock(SqlConnection session, string schema) : OutboxRowLock
    {
        private SqlTransaction? transaction;

        internal async Task TakeAsync(Guid id, CancellationToken token)
        {
            await session.OpenAsync(token);
            transaction = (SqlTransaction)await session.BeginTransactionAsync(token);
            await using var command = new SqlCommand($"""
                select 1 from [{schema}].orcacore_workflow_records with (updlock, holdlock, rowlock)
                where family = 'outbox' and key_digest = hashbytes('SHA2_256', @key)
                """, session, transaction);
            command.Parameters.AddWithValue("@key", id.ToString("D"));
            Assert.NotNull(await command.ExecuteScalarAsync(token));
        }

        public override async Task<bool> HasWaiterAsync(CancellationToken token)
        {
            await using var command = new SqlCommand(
                "select count(*) from sys.dm_exec_requests where blocking_session_id = @@spid and wait_type like 'LCK_M_%'",
                session, transaction);
            return (int)(await command.ExecuteScalarAsync(token))! > 0;
        }

        public override async ValueTask DisposeAsync()
        {
            if (transaction is not null) await transaction.DisposeAsync();
            await session.DisposeAsync();
        }
    }
}

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerOutboxTargetTests(SqlServerOutboxTargetStore store)
    : DatabaseOutboxTargetCertification(store), IClassFixture<SqlServerOutboxTargetStore>;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerOutboxLegacyTests(SqlServerOutboxTargetStore store)
    : OutboxLegacyCertification(store), IClassFixture<SqlServerOutboxTargetStore>
{
    // A damaged row is an integrity error, never a cleanup decision.
    [Theory]
    [InlineData("update {records} set state = 999 where family = 'outbox' and key_digest = hashbytes('SHA2_256', @key)", typeof(InvalidDataException), "1", "copies-differ")]
    [InlineData("update {records} set payload_json = json_modify(payload_json, '$.state', 999) where family = 'outbox' and key_digest = hashbytes('SHA2_256', @key)", typeof(InvalidDataException), "999", "unknown-state")]
    [InlineData("update {records} set payload_json = json_modify(payload_json, '$.state', 'Unreadable') where family = 'outbox' and key_digest = hashbytes('SHA2_256', @key)", typeof(JsonException), "Unreadable", "unknown-state")]
    public async Task DamagedRowFailsWithoutCleanup(string damage, Type error, string raw, string reported)
    {
        var token = TestContext.Current.CancellationToken;
        var row = new OutboxWrite(OutboxRecordId.New(), "invoice-notice", [7]);
        var id = await SeedAsync(WorkflowInstanceStatus.Completed, row);
        await store.PlantAsync(row.OutboxRecordId.Value, 1, token);
        var key = ("@key", (object)row.OutboxRecordId.Value.ToString("D"));
        // The schema keeps the two copies together. Only a store that lost this constraint can disagree.
        Assert.Contains("ck_orcacore_work_coordinates",
            (await Assert.ThrowsAsync<SqlException>(() => store.ExecuteAsync(damage, token, key))).Message, StringComparison.Ordinal);
        await store.ExecuteAsync("alter table {records} nocheck constraint ck_orcacore_work_coordinates", token);
        await store.ExecuteAsync(damage, token, key);
        var before = await store.EvidenceAsync(token);
        var maintenance = store.Host.GetRequiredService<IWorkflowProviderMaintenanceStore>();
        var request = new WorkflowProviderMaintenanceRequest(id, DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync(error, () => maintenance.InspectForMaintenanceAsync(id, token));
        await Assert.ThrowsAsync(error, () => maintenance.ArchiveForMaintenanceAsync(request, token));
        await Assert.ThrowsAsync(error, () => maintenance.PurgeForMaintenanceAsync(request, token));
        var finding = Assert.Single(await store.InventoryAsync(token), f => f.RecordKey == row.OutboxRecordId.Value.ToString("D"));
        Assert.Equal((row.Kind, 0, 0L, raw, reported), (finding.Kind, finding.Attempt, finding.Generation, finding.RawState, finding.Finding));
        Assert.Equal(before, await store.EvidenceAsync(token));
        Assert.Equal(2, await store.ExecuteAsync(
            "select count(*) from {records} where instance_id = @id and family in ('outbox','summary')", token, ("@id", id.Value)));
        await store.PlantAsync(row.OutboxRecordId.Value, 1, token);
        await store.ExecuteAsync("alter table {records} with check check constraint ck_orcacore_work_coordinates", token);
    }
}
