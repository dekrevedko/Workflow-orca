using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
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
