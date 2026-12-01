using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlResourceConfirmationTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [ClassData<ResourceConfirmationCertification.Schedules>]
    public async Task ResourceConfirmation_Protocol(ResourceConfirmationCertification.Case schedule)
    {
        var schema = "rc_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await ResourceConfirmationCertification.RunAsync(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, schema)),
            typeof(PostgreSqlDurableProviderOptions), schedule);
    }
}
