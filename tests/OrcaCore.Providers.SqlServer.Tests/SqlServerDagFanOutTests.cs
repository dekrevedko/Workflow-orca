using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagFanOutTests(SqlServerContainerFixture container)
{
    [Fact]
    public async Task DagScheduler_DoesNotLookAheadAcrossLargeFanOut()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var token = TestContext.Current.CancellationToken;
        await DagRunCertification.NoLookAheadAcrossLargeFanOutAsync(
            new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)), token);

        // The checkpoint and tail can agree even if the native node index was
        // not updated. Check the derived states across every batch boundary.
        await using var connection = new SqlConnection(container.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        var table = SqlServerSchema.QuoteSchema(schema) + ".[dag_run_nodes]";
        command.CommandText = $"""
            select n.ordinal, n.node_id, n.state, n.child_id, n.ready_at, r.completed_at, n.failure_code
            from {table} n join {table} r on n.run_id = r.run_id
            where r.node_id = 'root' and r.state = 'Succeeded' and n.ordinal > 0
            order by n.ordinal
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        for (var ordinal = 1; ordinal <= 10_000; ordinal++)
        {
            Assert.True(await reader.ReadAsync(token));
            Assert.Equal(ordinal, reader.GetInt32(0));
            Assert.Equal($"dependent-{ordinal - 1:D5}", reader.GetString(1));
            Assert.Equal(ordinal == 1 ? "StartAuthorized" : "Ready", reader.GetString(2));
            Assert.Equal(ordinal != 1, reader.IsDBNull(3));
            Assert.Equal(reader.GetFieldValue<DateTimeOffset>(5), reader.GetFieldValue<DateTimeOffset>(4));
            Assert.True(reader.IsDBNull(6));
        }
        Assert.False(await reader.ReadAsync(token));
    }
}
