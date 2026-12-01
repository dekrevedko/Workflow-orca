using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.SqlServer.Tests;
[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceSettlementProcessTests(SqlServerContainerFixture database) 
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceSettlement_ProcessDeath(bool expired)
    {
        var ct = TestContext.Current.CancellationToken; var schema = SqlServerContainerFixture.CreateSchemaName();
        var table = "r05_physical_" + Guid.CreateVersion7().ToString("N");
        await using (var db = new SqlConnection(database.ConnectionString))
        {
            await db.OpenAsync(ct); await using var command = db.CreateCommand();
            command.CommandText = $"create table dbo.{table} (id varchar(36) primary key, payload nvarchar(max) not null)";
            await command.ExecuteNonQueryAsync(ct);
            command.CommandText = $"create table dbo.{table}_jobs (job_key varchar(64) primary key, phase varchar(20) not null, actor varchar(80) not null, effects int not null, payload nvarchar(max) not null)";
            await command.ExecuteNonQueryAsync(ct);
        }
        await ResourceSettlementProcessCertification.ControllerAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)), typeof(SqlServerDurableProviderOptions),
            typeof(SqlServerResourceSettlementProcessWorker).Assembly.Location, typeof(SqlServerResourceSettlementProcessWorker).FullName + ".DatabaseWorker",
            database.ConnectionString, schema, table, expired, new(() => new SqlConnection(database.ConnectionString), "dbo." + table));
    }
}
public sealed class SqlServerResourceSettlementProcessWorker
{
    public static bool IsWorker => ResourceSettlementProcessCertification.IsWorker;
    [Fact(Explicit = true, SkipUnless = nameof(IsWorker), Skip = "Invoked by the R05 actual post-entry process-death controller.")]
    public Task DatabaseWorker()
    {
        var connection = Environment.GetEnvironmentVariable("ORCA_R05_CONNECTION")!;
        var schema = Environment.GetEnvironmentVariable("ORCA_R05_SCHEMA")!;
        var table = Environment.GetEnvironmentVariable("ORCA_R05_TABLE")!;
        Assert.Matches("^r05_physical_[0-9a-f]{32}$", table);
        Assert.Matches("^orcacore_[0-9a-f]{32}$", schema);
        return ResourceSettlementProcessCertification.WorkerAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(connection, schema)), typeof(SqlServerDurableProviderOptions),
            new(() => new SqlConnection(connection), "dbo." + table));
    }
}
