using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.PostgreSql.Tests;
[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlResourceSettlementProcessTests(PostgreSqlResourceGovernanceCertificationTests.Database database) : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceSettlement_ProcessDeath(bool expired)
    {
        var ct = TestContext.Current.CancellationToken; var schema = "public";
        var table = "r05_physical_" + Guid.CreateVersion7().ToString("N");
        await using (var db = new NpgsqlConnection(database.ConnectionString))
        {
            await db.OpenAsync(ct); await using var command = db.CreateCommand();
            command.CommandText = $"create table public.{table} (id varchar(36) primary key, payload text not null)";
            await command.ExecuteNonQueryAsync(ct);
            command.CommandText = $"create table public.{table}_jobs (job_key varchar(64) primary key, phase varchar(20) not null, actor varchar(80) not null, effects int not null, payload text not null)";
            await command.ExecuteNonQueryAsync(ct);
        }
        await ResourceSettlementProcessCertification.ControllerAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, schema)), typeof(PostgreSqlDurableProviderOptions),
            typeof(PostgreSqlResourceSettlementProcessWorker).Assembly.Location, typeof(PostgreSqlResourceSettlementProcessWorker).FullName + ".DatabaseWorker",
            database.ConnectionString, schema, table, expired, new(() => new NpgsqlConnection(database.ConnectionString), "public." + table));
    }
}
public sealed class PostgreSqlResourceSettlementProcessWorker
{
    public static bool IsWorker => ResourceSettlementProcessCertification.IsWorker;
    [Fact(Explicit = true, SkipUnless = nameof(IsWorker), Skip = "Invoked by the R05 actual post-entry process-death controller.")]
    public Task DatabaseWorker()
    {
        var connection = Environment.GetEnvironmentVariable("ORCA_R05_CONNECTION")!;
        var schema = Environment.GetEnvironmentVariable("ORCA_R05_SCHEMA")!;
        var table = Environment.GetEnvironmentVariable("ORCA_R05_TABLE")!;
        Assert.Matches("^r05_physical_[0-9a-f]{32}$", table);
        Assert.Equal("public", schema);
        return ResourceSettlementProcessCertification.WorkerAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(connection, schema)), typeof(PostgreSqlDurableProviderOptions),
            new(() => new NpgsqlConnection(connection), "public." + table));
    }
}
