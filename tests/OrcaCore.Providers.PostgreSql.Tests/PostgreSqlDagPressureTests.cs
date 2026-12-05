using Microsoft.Extensions.DependencyInjection;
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
    }
}
