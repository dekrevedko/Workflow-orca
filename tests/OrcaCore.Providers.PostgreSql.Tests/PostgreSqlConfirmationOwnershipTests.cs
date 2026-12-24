using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlConfirmationOwnershipTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [Trait("AC", "AC-707")]
    [Trait("AC", "AC-708")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmationOwnership_RepairSurvivesCallerLoss(bool cancelAfterAcceptance)
    {
        var schema = "rc_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await ResourceSettlementCertification.ConfirmWhileOwnedAsync(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, schema)),
            typeof(PostgreSqlDurableProviderOptions), cancelAfterAcceptance);
    }
}
