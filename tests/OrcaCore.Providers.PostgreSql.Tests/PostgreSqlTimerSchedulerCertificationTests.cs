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
    public async Task WorkerRecoveryDoesNotDecodeUnrelatedHistory()
    {
        var token = TestContext.Current.CancellationToken;
        var provider = Assert.IsType<PostgreSqlWorkflowStore>(store);
        var due = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        await using var database = new Npgsql.NpgsqlConnection(container.GetConnectionString());
        await database.OpenAsync(token);
        await using var seed = database.CreateCommand();
        // A malformed Activity value trips jsonb_each if recovery inspects any
        // historical row before checking its due time. Avoid timing assertions.
        seed.CommandText = """
            insert into orcacore_instance_authority (instance_id, payload, recover_at)
            select lpad(to_hex(n), 32, '0')::uuid,
                   '{"Activation":{"Execution":"save","Readers":[]},"Activity":[],"Control":0}',
                   case when n%2=0 then now()+interval '1 day' end
            from generate_series(1, 1024) n;
            insert into orcacore_instance_authority (instance_id, payload, recover_at)
            select @id, jsonb_build_object('Instance', @id, 'Store', incarnation, 'Control', 0,
                'Activation', '{"Execution":"save","Readers":[]}'::jsonb)::text, now()
            from orcacore_execution_store where protocol=2;
            analyze orcacore_instance_authority;
            select incarnation from orcacore_execution_store where protocol=2;
            """;
        seed.Parameters.AddWithValue("id", due);
        var incarnation = Assert.IsType<Guid>(await seed.ExecuteScalarAsync(token));
        Task<IReadOnlyList<Guid>> Discover(bool compatible) =>
            WorkerSelectionCertification.SelectRecoveryAsync(provider, incarnation, compatible, token);

        Assert.Equal(due, Assert.Single(await Discover(true)));
        Assert.Empty(await Discover(false));
        // A due malformed row must still be inspected and fail closed.
        seed.CommandText = """
            update orcacore_instance_authority set recover_at=now()
            where instance_id='00000000-0000-0000-0000-000000000001'
            """;
        await seed.ExecuteNonQueryAsync(token);
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Discover(true));
        Assert.Equal(Npgsql.PostgresErrorCodes.InvalidParameterValue, error.SqlState);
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
        await using (var blocker = new Npgsql.NpgsqlConnection(container.GetConnectionString()))
            await InstanceOwnerTests.VerifyPostgreSqlClockAfterRowLockAsync(peer, blocker, TestContext.Current.CancellationToken);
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
