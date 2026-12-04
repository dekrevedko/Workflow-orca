using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDagSlowMappingTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();

    public async ValueTask InitializeAsync() => await container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    [Fact]
    public Task DagScheduler_SlowMapperHoldsNoTurnAcrossProviderDeadline()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var provider = new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public"));
        return DagRunCertification.SlowMappingDoesNotHoldTurnAsync(
            provider, () => clock.Now, clock.Advance,
            services => services.GetRequiredService<PostgreSqlWorkflowStore>().DagTransactionClock.TestUtcNow = () => clock.Now,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_RetainsReceiptAcrossVersionConflict()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        return DagRunCertification.RetainsReceiptAcrossVersionConflictAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            () => clock.Now, clock.Advance,
            services => services.GetRequiredService<PostgreSqlWorkflowStore>().DagTransactionClock.TestUtcNow = () => clock.Now,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_RenewsShortTurnWhileRemoteJoinQueues()
    {
        // Align the controlled clock to a value PostgreSQL preserves exactly.
        var clock = new Clock(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return DagRunCertification.RetainShortTurnWhileJoinQueuesAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            () => clock.Now, clock.Advance,
            services => services.GetRequiredService<PostgreSqlWorkflowStore>().DagTransactionClock.TestUtcNow = () => clock.Now,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_VisitsEligibleRunsOncePerWave() =>
        DagRunCertification.VisitsEligibleRunsOncePerWaveAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            TestContext.Current.CancellationToken);

    [Fact]
    public Task DagScheduler_RetainsReceiptAcrossCapacityDeferral() =>
        DagRunCertification.RetainsReceiptAcrossCapacityDeferralAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            TestContext.Current.CancellationToken);
}
