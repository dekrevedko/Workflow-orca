using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerContractCatalogTests(SqlServerContainerFixture database)
{
    [Fact]
    public async Task Catalog_ContendingHostsPreserveAtomicityAndRejectStaleIncarnations()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var options = new SqlServerDurableProviderOptions(database.ConnectionString, schema);
        await ContractCatalogCertification.AssertRelationalAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(options),
            async () =>
            {
                await using var connection = new SqlConnection(database.ConnectionString);
                await connection.OpenAsync(token);
                await using var command = new SqlCommand(
                    $"update [{schema}].orcacore_execution_store set incarnation=newid()", connection);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
            }, token);
    }

    [Fact]
    public async Task WaitContract_IsPublishedOnlyWithTheWinningAppend()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var options = new SqlServerDurableProviderOptions(database.ConnectionString, schema);
        ServiceProvider Build() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(options).BuildServiceProvider();
        await using var first = Build();
        await using var second = Build();
        await ContractCatalogCertification.AssertWaitAppendAsync(first, second, token, async fail =>
        {
            await using var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync(token);
            var sql = fail
                ? $"""
                   create trigger [{schema}].reject_catalog on [{schema}].orcacore_contract_bindings
                      after insert as begin throw 50001, 'catalog insert fault', 1; end
                   """
                : $"drop trigger [{schema}].reject_catalog";
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(token);
        });
    }
}
