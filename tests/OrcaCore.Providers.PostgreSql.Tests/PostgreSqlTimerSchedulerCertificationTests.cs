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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-704")]
    public async Task LocalTimeoutRetainsCapacityUntilReturn(bool beforePublication)
    {
        await InstanceOwnerTests.VerifyLocalReturnAsync((IWorkflowEventStore)CreateTimerScheduler(), beforePublication,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task CoalescedResourceWakeDrainsEveryEligiblePage()
    {
        await InstanceOwnerTests.VerifyCoalescedPagesAsync((IWorkflowEventStore)CreateTimerScheduler(), TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task LocalQueueRetiresCancelledAndTransferredWaits()
    {
        await InstanceOwnerTests.VerifyLocalQueueAsync((IWorkflowEventStore)CreateTimerScheduler(), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-704")]
    public async Task CommittedStartOutlivesSharedTurn(bool local)
    {
        await InstanceOwnerTests.VerifyLateSharedGrantAsync((IWorkflowEventStore)CreateTimerScheduler(), local,
            TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(61000)]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-3)]
    [InlineData(-4)]
    [Trait("AC", "AC-704")]
    public async Task LocalDispatchConfirmation(int replyMs)
    {
        await InstanceOwnerTests.VerifyLocalReplyAsync((IWorkflowEventStore)CreateTimerScheduler(), replyMs,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task BlockedBudgetAllowsIndependentCatalogAppendCancellationAndRecovery()
    {
        var token = TestContext.Current.CancellationToken;
        var barrier = new InstanceOwnerTests.BudgetBarrier();
        await using var database = new Npgsql.NpgsqlConnection(container.GetConnectionString());
        await using var writer = new PostgreSqlWorkflowStore(container.GetConnectionString(),
            options: new PostgreSqlWorkflowStoreOptions
            {
                BeforeCommitAsync = async (_, ct) =>
                {
                    // The test owns this database. B starts only after A's first
                    // write to the budget table, including a missing key.
                    await using var probe = database.CreateCommand();
                    probe.CommandText = """
                        select exists(select 1 from pg_locks
                          where relation='orcacore_ordinary_budgets'::regclass
                            and mode='RowExclusiveLock' and granted)
                        """;
                    if (await probe.ExecuteScalarAsync(ct) is true) await barrier.ReachAsync();
                }
            });
        await writer.InitializeAsync(token);
        await InstanceOwnerTests.VerifyOrdinaryIsolationAsync(writer, (IWorkflowEventStore)CreateTimerScheduler(),
            barrier, token, database);
    }

    [Fact]
    [Trait("AC", "AC-704")]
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
