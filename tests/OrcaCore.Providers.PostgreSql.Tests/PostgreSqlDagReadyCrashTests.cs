using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDagReadyCrashTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();

    public async ValueTask InitializeAsync() => await container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    [Theory]
    [InlineData("ready-before-ack")]
    [InlineData("ready-after-ack")]
    [InlineData("ready-poisoned")]
    [InlineData("ready-while-mapper")]
    public Task DagReadyHint_DiscoveryRecoversAfterProcessDeath(string cut) =>
        DagProcessRestartCertification.RunReadyCrashAsync(
            "postgres", container.GetConnectionString(), "public", cut, TestContext.Current.CancellationToken);
}
