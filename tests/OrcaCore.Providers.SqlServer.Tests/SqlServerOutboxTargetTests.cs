using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

public sealed class SqlServerOutboxTargetStore(SqlServerContainerFixture database) : OutboxTargetStore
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
}

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerOutboxTargetTests(SqlServerOutboxTargetStore store)
    : OutboxTargetCertification(store), IClassFixture<SqlServerOutboxTargetStore>;
