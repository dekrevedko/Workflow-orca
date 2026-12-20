using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlContractCatalogTests
{
    [Fact]
    public async Task Catalog_ContendingHostsPreserveAtomicityAndRejectStaleIncarnations()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        var options = new PostgreSqlDurableProviderOptions(database.GetConnectionString(), "public");
        await ContractCatalogCertification.AssertRelationalAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(options),
            async () =>
            {
                await using var connection = new NpgsqlConnection(database.GetConnectionString());
                await connection.OpenAsync(token);
                await using var command = new NpgsqlCommand(
                    "update orcacore_execution_store set incarnation=gen_random_uuid()", connection);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
            }, token);
    }

    [Fact]
    public async Task WaitContract_IsPublishedOnlyWithTheWinningAppend()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        var options = new PostgreSqlDurableProviderOptions(database.GetConnectionString(), "public");
        ServiceProvider Build() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(options).BuildServiceProvider();
        await using var first = Build();
        await using var second = Build();
        await ContractCatalogCertification.AssertWaitAppendAsync(first, second, token, async fail =>
        {
            await using var connection = new NpgsqlConnection(database.GetConnectionString());
            await connection.OpenAsync(token);
            var sql = fail
                ? """
                  create function reject_catalog() returns trigger language plpgsql as
                      $$ begin raise exception 'catalog insert fault'; end $$;
                  create trigger reject_catalog after insert on orcacore_contract_bindings
                      for each row execute function reject_catalog()
                  """
                : "drop trigger reject_catalog on orcacore_contract_bindings; drop function reject_catalog()";
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(token);
        });
    }
}
