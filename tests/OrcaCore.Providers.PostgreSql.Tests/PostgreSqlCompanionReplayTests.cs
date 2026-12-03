using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlCompanionReplayTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();

    public async ValueTask InitializeAsync() => await container.StartAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => container.DisposeAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CompanionReplay_AdoptsJobAndConsumesStableWatcherReport(bool early) =>
        CompanionReplayCertification.RunAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions), early);
}
