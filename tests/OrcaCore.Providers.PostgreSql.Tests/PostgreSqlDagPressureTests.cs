using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgreSqlDagPressureCollection
{
    public const string Name = "PostgreSQL DAG pressure gauges";
}

[Trait(Traits.Container, "PostgreSql")]
[Collection(PostgreSqlDagPressureCollection.Name)]
public sealed class PostgreSqlDagPressureTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();

    public async ValueTask InitializeAsync() => await container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    [Fact]
    public Task DagScheduler_PublicRemoteCancellationRetiresLiveLane() =>
        DagRunCertification.CancelsParkedDagFromAnotherHostAndRetiresLiveLaneAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task DagPressure_ClassifiesAllOutboxStatesByLane()
    {
        var token = TestContext.Current.CancellationToken;
        await using var store = new PostgreSqlWorkflowStore(container.GetConnectionString(), TimeProvider.System);
        await store.InitializeAsync(token);
        await DagRunCertification.ExactDagPressureAsync(store, store, token);

        // Three runs are marked stuck and one is progressing. Clearing the flags
        // must leave the fourth row untouched, and another pass must be read-only.
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(token);
        async Task<string[]> RowVersionsAsync()
        {
            await using var query = new NpgsqlCommand(
                "select array_agg(xmin::text order by run_id) from dag_runs", connection);
            return Assert.IsType<string[]>(await query.ExecuteScalarAsync(token));
        }

        var initial = await RowVersionsAsync();
        Assert.Equal(4, initial.Length);
        var recent = new WorkflowOperatorStatisticsRequest(DateTimeOffset.UtcNow, TimeSpan.FromHours(1));
        await store.RefreshStuckStateAsync(recent, token);
        var cleared = await RowVersionsAsync();
        Assert.Equal(3, initial.Zip(cleared).Count(pair => pair.First != pair.Second));
        Assert.Equal(0, (await store.GetOperatorStatisticsAsync(token)).Pressure.StuckDagRunCount);
        await store.RefreshStuckStateAsync(recent, token);
        Assert.Equal(cleared, await RowVersionsAsync());
    }
}
