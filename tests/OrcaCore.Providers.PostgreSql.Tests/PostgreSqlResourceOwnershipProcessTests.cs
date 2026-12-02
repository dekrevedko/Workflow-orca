using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlResourceOwnershipProcessTests(PostgreSqlResourceGovernanceCertificationTests.Database database)
    : IClassFixture<PostgreSqlResourceGovernanceCertificationTests.Database>
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ResourceOwnership_ProcessDeath(int cut)
    {
        var counter = "r03_body_" + Guid.CreateVersion7().ToString("N");
        await using (var connection = new NpgsqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = $"create table public.{counter} (instance text primary key, token text not null, operation text not null, attempt integer not null, entries integer not null, returns integer not null)";
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        await ResourceOwnershipProcessCertification.ControllerAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(database.ConnectionString, "public")),
            typeof(PostgreSqlDurableProviderOptions), typeof(PostgreSqlResourceOwnershipProcessWorker).Assembly.Location,
            typeof(PostgreSqlResourceOwnershipProcessWorker).FullName + ".DatabaseWorker", database.ConnectionString, "public", counter, cut,
            async ct =>
            {
                await using var connection = new NpgsqlConnection(database.ConnectionString); await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand(); command.CommandText = $"select entries, returns, instance, token, operation, attempt from public.{counter}";
                await using var rows = await command.ExecuteReaderAsync(ct);
                if (!await rows.ReadAsync(ct)) return new(0, 0, null, null, null, null);
                var result = new ResourceOwnershipProcessCertification.PhysicalCounts(rows.GetInt32(0), rows.GetInt32(1), rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetInt32(5));
                Assert.False(await rows.ReadAsync(ct)); return result;
            });
    }
}

public sealed class PostgreSqlResourceOwnershipProcessWorker
{
    public static bool IsWorker => ResourceOwnershipProcessCertification.IsWorker;
    [Fact(Explicit = true, SkipUnless = nameof(IsWorker), Skip = "Invoked by the R03 OS-death controller.")]
    public Task DatabaseWorker()
    {
        var endpoint = Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_CONNECTION")!;
        var schema = Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_SCHEMA")!;
        var counter = Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_COUNTER")!;
        Assert.Matches("^r03_body_[0-9a-f]{32}$", counter); Assert.Equal("public", schema);
        return ResourceOwnershipProcessCertification.WorkerAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(endpoint, schema)), typeof(PostgreSqlDurableProviderOptions),
            async (entry, entering, ct) =>
            {
                await using var connection = new NpgsqlConnection(endpoint); await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = entering
                    ? $"insert into public.{counter} (instance, token, operation, attempt, entries, returns) values ($1, $2, $3, $4, 1, 0) on conflict(instance) do update set entries={counter}.entries+1 where {counter}.token=$2 and {counter}.operation=$3 and {counter}.attempt=$4"
                    : $"update public.{counter} set returns=returns+1 where instance=$1 and token=$2 and operation=$3 and attempt=$4";
                command.Parameters.AddWithValue(entry.Instance); command.Parameters.AddWithValue(entry.Token);
                command.Parameters.AddWithValue(entry.Operation); command.Parameters.AddWithValue(entry.Attempt);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
            });
    }
}
