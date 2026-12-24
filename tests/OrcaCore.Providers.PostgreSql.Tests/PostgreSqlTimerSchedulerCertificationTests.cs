using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlTimerSchedulerCertificationTests : TimerSchedulerCertificationTests, IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();
    private PostgreSqlWorkflowStore? store;

    public async ValueTask InitializeAsync()
    {
        await container.StartAsync(TestContext.Current.CancellationToken);
        store = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await store.InitializeAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (store is not null)
        {
            await store.DisposeAsync();
        }

        await container.DisposeAsync();
    }

    [Fact]
    [Trait("AC", "AC-702")]
    public async Task AtomicOrdinaryDispatch()
    {
        await using var peer = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await peer.InitializeAsync(TestContext.Current.CancellationToken);
        await using var database = new Npgsql.NpgsqlConnection(container.GetConnectionString());
        await InstanceOwnerTests.VerifyOrdinaryAsync((IWorkflowEventStore)CreateTimerScheduler(),
            peer, TestContext.Current.CancellationToken, database);
    }

    [Fact]
    [Trait("AC", "AC-648")]
    public async Task BlockedOwnerRenewalTimesOutAndCannotReviveAfterTakeover()
    {
        await using var peer = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await peer.InitializeAsync(TestContext.Current.CancellationToken);
        await InstanceOwnerTests.VerifyBlockedRenewalAsync((IWorkflowEventStore)CreateTimerScheduler(),
            peer, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-648")]
    public async Task CompetingStoresRejectExpiredExecutionAuthority()
    {
        await using var peer = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await peer.InitializeAsync(TestContext.Current.CancellationToken);
        await using var dataSource = Npgsql.NpgsqlDataSource.Create(container.GetConnectionString());
        await InstanceOwnerTests.VerifyStoreAsync((IWorkflowEventStore)CreateTimerScheduler(),
            TestContext.Current.CancellationToken, peer, new PostgreSqlResourceGovernanceStore(dataSource));
    }

    [Fact]
    [Trait("AC", "AC-651")]
    public async Task ReplacementRejectsStaleTimerAndContinuationDisposition()
    {
        await using var peer = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await peer.InitializeAsync(TestContext.Current.CancellationToken);
        await VerifyCompetingStoresAsync(CreateTimerScheduler(), peer, TestContext.Current.CancellationToken);
    }

    protected override ITimerScheduler CreateTimerScheduler()
    {
        return store ?? throw new InvalidOperationException("PostgreSQL timer scheduler is not initialized.");
    }
}
