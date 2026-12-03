using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDagAuthoredOrderTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();

    public async ValueTask InitializeAsync() => await container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DagScheduler_AdmitsSimultaneousReadyRootsInAuthoredOrder(bool secondHost) =>
        DagRunCertification.AuthoredReadyOrderAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            secondHost, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagScheduler_DiscardsHigherMappingWhenLowerOrdinalBecomesReady() =>
        DagRunCertification.LowerReadyInvalidatesHigherMappingAsync(
            new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            TestContext.Current.CancellationToken);
}
