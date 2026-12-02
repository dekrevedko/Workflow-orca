using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceOwnershipProcessTests(SqlServerContainerFixture container)
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ResourceOwnership_ProcessDeath(int cut)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var counter = "r03_body_" + Guid.CreateVersion7().ToString("N");
        await using (var connection = new SqlConnection(container.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = $"create table dbo.{counter} (instance nvarchar(100) primary key, token nvarchar(500) not null, operation nvarchar(500) not null, attempt int not null, entries int not null, returns int not null)";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        await ResourceOwnershipProcessCertification.ControllerAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), typeof(SqlServerResourceOwnershipProcessWorker).Assembly.Location,
            typeof(SqlServerResourceOwnershipProcessWorker).FullName + ".DatabaseWorker", container.ConnectionString, schema, counter, cut,
            async ct =>
            {
                await using var connection = new SqlConnection(container.ConnectionString); await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand(); command.CommandText = $"select entries, returns, instance, token, operation, attempt from dbo.{counter}";
                await using var rows = await command.ExecuteReaderAsync(ct);
                if (!await rows.ReadAsync(ct)) return new(0, 0, null, null, null, null);
                var result = new ResourceOwnershipProcessCertification.PhysicalCounts(rows.GetInt32(0), rows.GetInt32(1), rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetInt32(5));
                Assert.False(await rows.ReadAsync(ct)); return result;
            });
    }
}

public sealed class SqlServerResourceOwnershipProcessWorker
{
    public static bool IsWorker => ResourceOwnershipProcessCertification.IsWorker;
    [Fact(Explicit = true, SkipUnless = nameof(IsWorker), Skip = "Invoked by the R03 OS-death controller.")]
    public Task DatabaseWorker()
    {
        var endpoint = Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_CONNECTION")!;
        var schema = Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_SCHEMA")!;
        var counter = Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_COUNTER")!;
        Assert.Matches("^r03_body_[0-9a-f]{32}$", counter); Assert.Matches("^orcacore_[0-9a-f]{32}$", schema);
        return ResourceOwnershipProcessCertification.WorkerAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(endpoint, schema)), typeof(SqlServerDurableProviderOptions),
            async (entry, entering, ct) =>
            {
                await using var connection = new SqlConnection(endpoint); await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = entering
                    ? $"if exists(select 1 from dbo.{counter} where instance=@instance) update dbo.{counter} set entries=entries+1 where instance=@instance and token=@token and operation=@operation and attempt=@attempt; else insert into dbo.{counter} (instance,token,operation,attempt,entries,returns) values (@instance,@token,@operation,@attempt,1,0);"
                    : $"update dbo.{counter} set returns=returns+1 where instance=@instance and token=@token and operation=@operation and attempt=@attempt";
                command.Parameters.AddWithValue("@instance", entry.Instance); command.Parameters.AddWithValue("@token", entry.Token);
                command.Parameters.AddWithValue("@operation", entry.Operation); command.Parameters.AddWithValue("@attempt", entry.Attempt);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
            });
    }
}
