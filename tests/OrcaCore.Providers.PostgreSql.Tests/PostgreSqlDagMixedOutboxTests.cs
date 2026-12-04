using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDagMixedOutboxTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();

    public async ValueTask InitializeAsync() => await container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    [Theory]
    [InlineData("handoff-before-intent")]
    [InlineData("handoff-after-intent")]
    [InlineData("handoff-before-join")]
    [InlineData("handoff-after-join")]
    [InlineData("handoff-after-join-ack")]
    public Task DagFacade_HealthyChildHandoffSurvivesProcessDeath(string cut) => DagProcessRestartCertification.RunHealthyHandoffAsync(
        "postgres", container.GetConnectionString(), "public", cut, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFacade_AddressedObserverSurvivesProcessDeath() => DagProcessRestartCertification.RunAddressedObserverCrashAsync(
        "postgres", container.GetConnectionString(), "public", TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFacade_MixedOutboxAndPrivateLineageSurviveProcessRestart() => DagProcessRestartCertification.RunMixedOutboxAsync(
        "postgres", container.GetConnectionString(), "public", TestContext.Current.CancellationToken);
}
