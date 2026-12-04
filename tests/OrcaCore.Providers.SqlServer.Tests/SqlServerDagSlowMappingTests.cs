using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagSlowMappingTests(SqlServerContainerFixture container)
{
    [Fact]
    public Task DagScheduler_SlowMapperHoldsNoTurnAcrossProviderDeadline()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var provider = new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(
            new(container.ConnectionString, SqlServerContainerFixture.CreateSchemaName()));
        return DagRunCertification.SlowMappingDoesNotHoldTurnAsync(
            provider, () => clock.Now, clock.Advance,
            services => services.GetRequiredService<SqlServerWorkflowStore>().DagTransactionClock.TestUtcNow = () => clock.Now,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_RetainsReceiptAcrossVersionConflict()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DagRunCertification.RetainsReceiptAcrossVersionConflictAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            () => clock.Now, clock.Advance,
            services => services.GetRequiredService<SqlServerWorkflowStore>().DagTransactionClock.TestUtcNow = () => clock.Now,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_RenewsShortTurnWhileRemoteJoinQueues()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DagRunCertification.RetainShortTurnWhileJoinQueuesAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            () => clock.Now, clock.Advance,
            services => services.GetRequiredService<SqlServerWorkflowStore>().DagTransactionClock.TestUtcNow = () => clock.Now,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_VisitsEligibleRunsOncePerWave()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DagRunCertification.VisitsEligibleRunsOncePerWaveAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_RetainsReceiptAcrossCapacityDeferral()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DagRunCertification.RetainsReceiptAcrossCapacityDeferralAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            TestContext.Current.CancellationToken);
    }
}
