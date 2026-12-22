using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;
using ProjectionActiveWaitSnapshot = OrcaCore.Abstractions.Providers.WorkflowProjectionActiveWaitSnapshot;
using ProjectionWorkflowInstanceSnapshot = OrcaCore.Abstractions.Providers.WorkflowProjectionSnapshot;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlProviderCertificationTests : ContinueAsNewCertificationTests, IAsyncLifetime
{
    private readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("orcacore")
        .WithUsername("orcacore")
        .WithPassword("orcacore")
        .Build();
    private PostgreSqlWorkflowStore? certificationStore;

    public async ValueTask InitializeAsync()
    {
        await container.StartAsync(TestContext.Current.CancellationToken);
        certificationStore = new PostgreSqlWorkflowStore(
            container.GetConnectionString(),
            new FixedTimeProvider(MigrationAppliedAt()));
        await certificationStore.InitializeAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (certificationStore is not null)
        {
            await certificationStore.DisposeAsync();
        }

        await container.DisposeAsync();
    }

    protected override IProviderCertificationFixture CreateFixture()
    {
        return new PostgreSqlProviderCertificationFixture(
            certificationStore ?? throw new InvalidOperationException("PostgreSQL certification store is not initialized."));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("stale-uid")]
    [InlineData("nonterminal")]
    public Task CompanionTerminalReport_ContinuesUnderOriginalLease(string scenario) =>
        CompanionTerminalReportCertification.RunAsync(
            new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions), scenario);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task PromotedReservation_WakesDrainedSuccessor(bool resize, bool cancelBeforeAdoption) =>
        CompanionTerminalReportCertification.PromotedReservation_WakesDrainedSuccessorAsync(
            new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions), resize, cancelBeforeAdoption);

    [Theory]
    [ClassData<DurableResourceGrantRaceCertification.AtomicAdmissionSchedules>]
    public Task ResourceAdmission_MultiPool(DurableResourceGrantRaceCertification.AtomicAdmissionCase schedule)
    {
        return DurableResourceGrantRaceCertification.AtomicAdmissionAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions), schedule);
    }

    [Fact]
    public Task ResourceResize_GrantsEligiblePartitionQueue()
    {
        return DurableResourceGrantRaceCertification.ResizeQueueAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions));
    }

    [Fact]
    [Trait("AC", "AC-690")]
    public Task ReplacementUsesTheRecordedDueTime()
    {
        return ContinuationPolicyCertification.VerifyAsync(() =>
            new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            5, TestContext.Current.CancellationToken);
    }

    [Theory]
    [ClassData<DurableContinuationCertification.Schedules>]
    [Trait("AC", "DR-AC-015")]
    public async Task DurableContinuation_StaleOwner(DurableContinuationCertification.Schedule schedule)
    {
        var actors = new List<PostgreSqlWorkflowStore>();
        try
        {
            await DurableContinuationCertification.RunAsync(() =>
            {
                var store = new PostgreSqlWorkflowStore(container.GetConnectionString(), new FixedTimeProvider(MigrationAppliedAt()));
                actors.Add(store); return new PostgreSqlProviderCertificationFixture(store);
            }, schedule);
        }
        finally { foreach (var store in actors) await store.DisposeAsync(); }
    }

    [Theory]
    [ClassData<DurableHandoffCertification.Cuts>]
    public async Task DurableHandoff_IndependentOwners(DurableHandoffCertification.Cut cut)
    {
        var actors = new List<PostgreSqlWorkflowStore>();
        try
        {
            await DurableHandoffCertification.RunAsync(() =>
            {
                var store = new PostgreSqlWorkflowStore(container.GetConnectionString(), new FixedTimeProvider(MigrationAppliedAt()));
                actors.Add(store);
                return new PostgreSqlProviderCertificationFixture(store);
            }, cut);
        }
        finally { foreach (var store in actors) await store.DisposeAsync(); }
    }

    [Theory]
    [InlineData(DurableResourceGrantRaceCertification.ResizeRace.BlockedHead)]
    [InlineData(DurableResourceGrantRaceCertification.ResizeRace.OwnerCancels)]
    [InlineData(DurableResourceGrantRaceCertification.ResizeRace.HolderReleases)]
    public Task ResourceResize_FifoRace(DurableResourceGrantRaceCertification.ResizeRace schedule)
    {
        return DurableResourceGrantRaceCertification.ResizeRaceAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions), schedule);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ResourceGrant_ActiveWinnerRetainsTicket(bool competingAppend)
    {
        return DurableResourceGrantRaceCertification.RunAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions), competingAppend);
    }

    [Theory]
    [InlineData(DurableResourceGrantRaceCertification.RecoveryCase.ResumeReserved)]
    [InlineData(DurableResourceGrantRaceCertification.RecoveryCase.CloseReserved)]
    [InlineData(DurableResourceGrantRaceCertification.RecoveryCase.CloseEmpty)]
    [InlineData(DurableResourceGrantRaceCertification.RecoveryCase.CloseJournalled)]
    [InlineData(DurableResourceGrantRaceCertification.RecoveryCase.ResumePromoted)]
    [InlineData(DurableResourceGrantRaceCertification.RecoveryCase.CloseQueued)]
    [InlineData(DurableResourceGrantRaceCertification.RecoveryCase.CancelEmpty)]
    [InlineData(DurableResourceGrantRaceCertification.RecoveryCase.ReceiptReplay)]
    public Task ResourceGrant_Recovery(DurableResourceGrantRaceCertification.RecoveryCase schedule)
    {
        return DurableResourceGrantRaceCertification.RecoverAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions), schedule);
    }

    [Theory]
    [ClassData<DurableEventTimeoutCertification.Schedules>]
    public Task DurableEventTimeout_ReusedKey(DurableEventTimeoutCertification.Schedule schedule) =>
        DurableEventTimeoutCertification.RunAsync(CreateFixture(), certificationStore!, schedule);

    [Theory]
    [InlineData("key")]
    [InlineData("json")]
    public Task DagFacade_CanonicalInputIntegrity(string corruption)
    {
        return DagRunCertification.FacadeCanonicalIntegrityAsync(() => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")), corruption, TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagFacade_RealProcessRestart() => DagProcessRestartCertification.RunAsync(
        "postgres", container.GetConnectionString(), "public", TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFacade_BindingAndLosslessness() => DagRunCertification.FacadeBindingsAsync(
        () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
        TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFacade_LevelTriggeredFaults() => DagRunCertification.FacadeFaultsAsync(
        () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
        TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-322")]
    public async Task PositionOnlyCommitRejectsASecondHostAtTheOldVersion(bool fiberFailure)
    {
        await using var other = await CreateStoreAsync();
        await RuntimePositionCertification.PositionOnlyCommitRejectsASecondHostAtTheOldVersion(
            certificationStore!, other, fiberFailure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-323")]
    public async Task InterleavedCheckpointLoadMustNotCommitPublishTwice(bool afterTail)
    {
        await using var other = await CreateStoreAsync();
        await RuntimePositionCertification.InterleavedCheckpointLoadMustNotCommitPublishTwice(
            certificationStore!, other, certificationStore!, afterTail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DagScheduler_CachedNoReadyRunRecoversRemoteJoinAfterLostWake(bool restartScheduler) =>
        DagRunCertification.RemoteJoinAfterLostWakeAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            restartScheduler, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagScheduler_UsesOnlyDirectDetachedResultfulOutputs() =>
        DagRunCertification.UsesOnlyDirectDetachedResultfulOutputsAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            TestContext.Current.CancellationToken);

    [Fact]
    public Task DagScheduler_ClassifiesMapperFaultsAndHostStop() =>
        DagRunCertification.ClassifiesMapperFaultsAndHostStopAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            TestContext.Current.CancellationToken);

    [Fact]
    public Task DagScheduler_EagerlyDecodesUnusedDependencyAndPreservesNull() =>
        DagRunCertification.EagerlyDecodesUnusedDependencyAndPreservesNullAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            TestContext.Current.CancellationToken);

    [Fact]
    public Task DagScheduler_ProgressesTwoRunsAndCancelsBlockedMapper() =>
        DagRunCertification.ShippedScheduler_ProgressesTwoRunsAndCancelsTheBlockedMapperAsync(
            new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(container.GetConnectionString(), "public")),
            TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public Task DagRetainedChild_DoesNotStarveHealthyRun(int batchSize) =>
        DagRunCertification.RetainedChildDoesNotStarveHealthyRunAsync(
            new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(
                new(container.GetConnectionString(), "public")), batchSize, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagCreationAndReplay_PersistAnIndependentAggregate() =>
        DagRunCertification.CreationAndReplayAsync(certificationStore!, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFencedAppend_AtomicallyPersistsInputsAndAddressedNotices() =>
        DagRunCertification.FencedAppendAndObserversAsync(certificationStore!, certificationStore!, TestContext.Current.CancellationToken);

    [Fact]
    public async Task DagLeaseQueue_UsesFifoAndAnAbsoluteTurnDeadline()
    {
        var time = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        certificationStore!.DagTransactionClock.TestUtcNow = () => time;
        await DagRunCertification.LeaseQueueAsync(certificationStore, () => time, duration => time += duration, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DagDeadWaiter_ExpiresWithoutBlockingTheLiveQueue()
    {
        var time = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        certificationStore!.DagTransactionClock.TestUtcNow = () => time;
        await DagRunCertification.DeadWaiterExpiresAsync(certificationStore, duration => time += duration, TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagTurnPurpose_RejectsForeignRecordsBeforeStorage() =>
        DagRunCertification.TurnPurposeRejectsForeignRecordsAsync(certificationStore!, certificationStore!, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagLastNode_RequiresAtomicRunClosure() =>
        DagRunCertification.LastNodeRequiresAtomicRunClosureAsync(certificationStore!, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFailureClosure_PreservesIndependentWorkAndDerivesTerminalOutcome() =>
        DagRunCertification.FailureClosureAndTerminalAsync(certificationStore!, TestContext.Current.CancellationToken);

    [Fact]
    public async Task DagObservers_CleanExpiredNoticesButRetainClaimsPoisonAndBusinessWork()
    {
        var time = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        certificationStore!.DagTransactionClock.TestUtcNow = () => time;
        await DagRunCertification.ObserverCleanupAsync(certificationStore, certificationStore, () => time, duration => time += duration, TestContext.Current.CancellationToken);
    }


    [Theory]
    [InlineData(DagRunCertification.WakeOrder.CursorFirst)]
    [InlineData(DagRunCertification.WakeOrder.AppendBeforeCursor)]
    [InlineData(DagRunCertification.WakeOrder.AckFirst)]
    [InlineData(DagRunCertification.WakeOrder.AppendBeforeAck)]
    public async Task DagFirstUsableWake_OperationsSerialize(DagRunCertification.WakeOrder order)
    {
        var token = TestContext.Current.CancellationToken;
        var tag = Guid.NewGuid().ToString("N");
        var barrierName = "wake-barrier-" + tag;
        var readerName = "wake-reader-" + tag;
        var writerName = "wake-writer-" + tag;

        string Connection(string name) => new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { ApplicationName = name }.ConnectionString;
        await using var writer = new PostgreSqlWorkflowStore(Connection(writerName));
        await using var reader = new PostgreSqlWorkflowStore(Connection(readerName));
        await writer.InitializeAsync(token);
        await reader.InitializeAsync(token);
        await using var barrier = new NpgsqlConnection(Connection(barrierName));
        await using var monitor = new NpgsqlConnection(container.GetConnectionString());
        const string lockRow = "select run_id from dag_runs where run_id=@id for update";
        const string subscriptions = "dag_run_subscriptions";
        const string detectBlock = """
            select 1 from pg_stat_activity waiter join pg_stat_activity holder
                on holder.pid=any(pg_blocking_pids(waiter.pid))
            where waiter.application_name=@waiter and holder.application_name=@holder
            """;

        var now = DagRunCertification.WakeTestTime();
        writer.DagTransactionClock.TestUtcNow = reader.DagTransactionClock.TestUtcNow = () => now;
        var readerFirst = order is DagRunCertification.WakeOrder.CursorFirst or DagRunCertification.WakeOrder.AckFirst;
        Task Block(string statement, Guid id, Func<Task> first, Func<Task> second, CancellationToken ct) =>
            DagRunCertification.ExerciseRelationalWakeOrderAsync(barrier, monitor, statement, id, detectBlock,
                barrierName, readerFirst ? readerName : writerName, readerFirst ? writerName : readerName, first, second, ct);
        if (order is DagRunCertification.WakeOrder.CursorFirst or DagRunCertification.WakeOrder.AppendBeforeCursor)
        {
            await DagRunCertification.WakeCursorRaceAsync(writer, reader, readerFirst, () => now, duration => now += duration,
                async (sub, first, second, ct) =>
                {
                    await Block(lockRow, sub.RunId, first, second, ct);
                    await DagRunCertification.AssertWakeCursorStoredAsync(monitor, subscriptions, sub.SubscriptionId,
                        readerFirst ? 3 : 1, now.AddSeconds(readerFirst ? 9 : 30), ct);
                }, token);
            return;
        }
        // Ack first holds a place in the wake's row-lock queue. To hold append first after
        // its FOR UPDATE of that wake, temporarily occupy the separate child-write ID.
        const string holdClaim = "select outbox_record_id from orcacore_outbox where outbox_record_id=@id for update";
        const string holdChild = """
            insert into orcacore_outbox(outbox_record_id,instance_id,kind,payload,state)
            values (@id,@id,'test-blocker',''::bytea,'Pending') returning outbox_record_id
            """;
        await DagRunCertification.WakeSettlementRaceAsync(writer, reader, readerFirst, now,
            (wake, child, first, second, ct) => Block(readerFirst ? holdClaim : holdChild,
                readerFirst ? wake : child, first, second, ct), token);
    }

    [Fact]
    public async Task DagObserverUpdates_OnlyWriteChangedRegistrations()
    {
        var token = TestContext.Current.CancellationToken;
        var now = DagRunCertification.WakeTestTime();
        var store = certificationStore!;
        store.DagTransactionClock.TestUtcNow = () => now;
        await using var monitor = new NpgsqlConnection(container.GetConnectionString());
        await monitor.OpenAsync(token);
        await using var setup = monitor.CreateCommand();
        // A statement trigger also catches UPDATEs that make a round trip but match zero rows.
        setup.CommandText = """
            create table subscription_update_probe (calls integer not null, rows_touched integer not null);
            insert into subscription_update_probe values (0, 0);
            create function record_subscription_update() returns trigger language plpgsql as $$
            begin
                update subscription_update_probe set calls = calls + 1,
                        rows_touched = rows_touched + (select count(*) from touched);
                return null;
            end;
            $$;
            create trigger observe_subscription_update after update on dag_run_subscriptions
                referencing new table as touched for each statement execute function record_subscription_update();
            """;
        await setup.ExecuteNonQueryAsync(token);
        async Task<(int Statements, int Rows)> CountUpdates()
        {
            await using var query = new NpgsqlCommand("select calls, rows_touched from subscription_update_probe", monitor);
            await using var reader = await query.ExecuteReaderAsync(token);
            (await reader.ReadAsync(token)).Should().BeTrue();
            return (reader.GetInt32(0), reader.GetInt32(1));
        }

        await DagRunCertification.PostgreSqlObserverUpdatesAsync(store, monitor, CountUpdates, now,
            duration => now += duration, token);
    }

    [Fact]
    public Task DagFirstUsableWake_DeliveryRetainsPayloadClaimLeaseAndHistory()
    {
        var now = DagRunCertification.WakeTestTime();
        var store = certificationStore!;
        store.DagTransactionClock.TestUtcNow = () => now;
        return DagRunCertification.WakeDeliveryAsync(store, () => now, duration => now += duration, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DagFirstUsableWake_CollidingCandidateRollsBack(bool previouslyStored) =>
        DagRunCertification.WakeCollisionAsync(certificationStore!, previouslyStored, TestContext.Current.CancellationToken);

    [Fact]
    public async Task DagObserverCapacity_SerializesAcrossStoresAndPreservesRenewal()
    {
        var time = DagRunCertification.WakeTestTime();
        var connection = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { MaxPoolSize = 1, Timeout = 5 };
        await using var other = new PostgreSqlWorkflowStore(connection.ConnectionString);
        await other.InitializeAsync(TestContext.Current.CancellationToken);
        certificationStore!.DagTransactionClock.TestUtcNow = () => time;
        other.DagTransactionClock.TestUtcNow = () => time;
        await DagRunCertification.ObserverCapacityAsync(certificationStore, other, duration => time += duration, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DagConcurrentLeaseRequests_SerializeAcrossStoreInstances()
    {
        await using var other = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await other.InitializeAsync(TestContext.Current.CancellationToken);
        await DagRunCertification.ConcurrentLeasesAsync(certificationStore!, other, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DagObservers_RecipientReplacementRejectsLateOldCleanup()
    {
        var time = DagRunCertification.WakeTestTime();
        await using var other = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await other.InitializeAsync(TestContext.Current.CancellationToken);
        certificationStore!.DagTransactionClock.TestUtcNow = () => time;
        other.DagTransactionClock.TestUtcNow = () => time;
        await DagRunCertification.ObserverRecipientReplacementAsync(certificationStore, other,
            () => time, duration => time += duration, TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagCancellationAndIntegrity_PreserveAdmissionsAndDeriveCancelledTerminal() =>
        DagRunCertification.CancellationAndIntegrityAsync(certificationStore!, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public Task DagCancellation_RejectsFreshBarrierOutsideRunning(int scenario) =>
        DagRunCertification.CancellationBarrierRejectsFreshWritesAsync(certificationStore!, scenario, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagAndWorkflowIdentities_CannotOwnTheSameGuid() =>
        DagRunCertification.CrossAggregateIdentityAsync(certificationStore!, certificationStore!, TestContext.Current.CancellationToken);

    [Fact]
    [Trait("AC", "AC-108")]
    public Task DefinitionFanoutInbox_UsesAtomicStablePerTargetOwnership() =>
        DefinitionFanoutInboxCertification.RunAsync(CreateFixture());

    [Fact]
    public Task StartOrDeliverInbox_UsesAtomicInputBoundIntentOwnership() =>
        StartOrDeliverInboxCertification.RunAsync(CreateFixture());

    [Fact]
    [Trait("AC", "AC-312")]
    public async Task OperationalStatisticsAndMaintenance_AreProviderAuthoritativeAndReferenceSafe()
    {
        var store = certificationStore ??
            throw new InvalidOperationException("PostgreSQL certification store is not initialized.");
        await OperationalMaintenanceCertification.RunAsync(
            store,
            store,
            store,
            store,
            store,
            store,
            OrcaCore.Abstractions.Diagnostics.OrcaCoreDiagnostics.PostgreSqlProviderName,
            TestContext.Current.CancellationToken);
        await using var restarted = new PostgreSqlWorkflowStore(
            container.GetConnectionString(),
            new FixedTimeProvider(MigrationAppliedAt()));
        await restarted.InitializeAsync(TestContext.Current.CancellationToken);
        var afterRestart = await restarted.GetOperatorStatisticsAsync(TestContext.Current.CancellationToken);
        afterRestart.Groups.Should().NotBeEmpty();
        afterRestart.Pressure.StreamEventCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public void OperationalPressure_DoesNotAggregateTheAppendOnlyEventTable()
    {
        PostgreSqlWorkflowStore.OperatorStatisticsPressureSql.Should()
            .NotContain("from orcacore_events",
                "a periodic fleet snapshot must not scan the append-only event relation");
        PostgreSqlWorkflowStore.OperatorStatisticsPressureSql.Should()
            .Contain("from orcacore_stream_heads",
                "event growth must include stream-only artifacts through a transactionally maintained stream head");
    }

    [Fact]
    public async Task MaintenancePurge_SerializesWithAConcurrentProviderCommitBeforeCheckingReferences()
    {
        // The provider now takes the authority row before its table locks.
        // Observe the exact blocking writer regardless of the lock class.
        var writerName = $"orcacore-writer-{Guid.CreateVersion7():N}";
        var cancellationToken = TestContext.Current.CancellationToken;
        var instanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var store = certificationStore ??
            throw new InvalidOperationException("PostgreSQL certification store is not initialized.");
        (await store.AppendAsync(
                Batch(
                    instanceId,
                    StreamVersion.Empty,
                    projection: Snapshot(instanceId, WorkflowStatus.Completed)),
                cancellationToken))
            .IsSuccess.Should().BeTrue();

        var writerReachedCommit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerOptions = new PostgreSqlWorkflowStoreOptions
        {
            BeforeCommitAsync = async (context, token) =>
            {
                if (!context.StreamId.InstanceId.Equals(instanceId))
                {
                    return;
                }

                writerReachedCommit.TrySetResult(true);
                await releaseWriter.Task.WaitAsync(token).ConfigureAwait(false);
            }
        };
        await using var writer = new PostgreSqlWorkflowStore(
            new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { ApplicationName = writerName }.ConnectionString,
            new FixedTimeProvider(MigrationAppliedAt()),
            writerOptions);
        await writer.InitializeAsync(cancellationToken);

        var maintenanceApplicationName = $"orcacore-maintenance-{Guid.CreateVersion7():N}";
        var maintenanceConnectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            ApplicationName = maintenanceApplicationName
        }.ConnectionString;
        await using var maintenance = new PostgreSqlWorkflowStore(
            maintenanceConnectionString,
            new FixedTimeProvider(MigrationAppliedAt()));
        await maintenance.InitializeAsync(cancellationToken);

        var outboxRecordId = new OutboxRecordId(Guid.CreateVersion7());
        var writerTask = writer.AppendAsync(
            Batch(
                instanceId,
                new StreamVersion(1),
                outbox: [new OutboxWrite(outboxRecordId, "maintenance-reference", [1])]),
            cancellationToken);
        await writerReachedCommit.Task.WaitAsync(cancellationToken);

        var purgeTask = maintenance.PurgeForMaintenanceAsync(
            new WorkflowProviderMaintenanceRequest(instanceId, MigrationAppliedAt()),
            cancellationToken);
        bool waitedForWriter;
        try
        {
            waitedForWriter = await WaitForLockOrCompletionAsync(
                maintenanceApplicationName,
                writerName,
                purgeTask,
                cancellationToken);
        }
        finally
        {
            releaseWriter.TrySetResult(true);
        }

        (await writerTask.WaitAsync(cancellationToken)).IsSuccess.Should().BeTrue();
        waitedForWriter.Should().BeTrue(
            "maintenance must serialize with provider writes before it checks live references");
        (await purgeTask.WaitAsync(cancellationToken)).Should().Be(
            new WorkflowProviderMaintenanceResult(
                WorkflowProviderMaintenanceDisposition.Rejected,
                WorkflowProviderMaintenanceBlocker.PendingOutboxDispatch));
        (await store.GetStateAsync(outboxRecordId, cancellationToken)).HasValue.Should().BeTrue();
    }

    [Fact]
    public async Task DefinitionFanoutInbox_RestartRetainsEnvelopeAndExactMembership()
    {
        var store = certificationStore ??
            throw new InvalidOperationException("PostgreSQL certification store is not initialized.");
        var definitionId = DefinitionId.New();
        var firstInstanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var secondInstanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var eventId = EventId.Create(Guid.CreateVersion7().ToString());
        var envelope = new DurableEventEnvelope
        {
            EventId = eventId,
            EventName = "definition-fanout-restart",
            EventContractVersion = 3,
            CorrelationId = CorrelationId.Create("definition-fanout-restart"),
            OccurredAt = MigrationAppliedAt(),
            Route = new DurableEventRouteEnvelope
            {
                Kind = "definition-fanout",
                DefinitionId = definitionId
            }
        };
        await store.ApplyAsync(
            [
                FanoutSnapshot(firstInstanceId, definitionId, DefinitionVersion.Initial),
                FanoutSnapshot(secondInstanceId, definitionId, new DefinitionVersion(2))
            ],
            TestContext.Current.CancellationToken);
        var request = new InboxDefinitionFanoutAcceptance(
            new InboxAcceptance(envelope, "definition-fanout-restart-envelope", envelope.OccurredAt),
            definitionId,
            MaximumTargetCount: 2);
        (await store.AcceptDefinitionFanoutAsync(request, TestContext.Current.CancellationToken))
            .Disposition.Should().Be(InboxAcceptanceCommitDisposition.Accepted);

        await using var replacement = await CreateStoreAsync();
        var targets = await replacement.ListDefinitionFanoutTargetsAsync(
            eventId,
            TestContext.Current.CancellationToken);
        var duplicate = await replacement.AcceptDefinitionFanoutAsync(
            request,
            TestContext.Current.CancellationToken);

        targets.Select(target => target.InstanceId).Should().BeEquivalentTo([firstInstanceId, secondInstanceId]);
        targets.Should().OnlyContain(target => target.EnvelopeFingerprint == "definition-fanout-restart-envelope");
        duplicate.Disposition.Should().Be(InboxAcceptanceCommitDisposition.Duplicate);
        duplicate.DefinitionFanoutTargets.Should().BeEquivalentTo([firstInstanceId, secondInstanceId]);
    }

    [Fact]
    public async Task StartOrDeliverInbox_RestartRetainsIntentThenMaterializesAllBoundEvents()
    {
        var store = certificationStore ??
            throw new InvalidOperationException("PostgreSQL certification store is not initialized.");
        var definitionId = DefinitionId.New();
        var definitionVersion = new DefinitionVersion(4);
        var startKey = $"start-restart-{Guid.CreateVersion7():N}";
        var input = "restart-workflow-input"u8.ToArray();
        var inputFingerprint = Convert.ToHexString(SHA256.HashData(input));
        var eventId = EventId.Create(Guid.CreateVersion7().ToString());
        var envelope = new DurableEventEnvelope
        {
            EventId = eventId,
            EventName = "start-or-deliver-restart",
            EventContractVersion = 2,
            CorrelationId = CorrelationId.Create("start-or-deliver-restart"),
            OccurredAt = MigrationAppliedAt(),
            PayloadContentType = "application/vnd.orcacore.fixed+json;v=1",
            Payload = "restart-event-payload"u8.ToArray(),
            Route = new DurableEventRouteEnvelope
            {
                Kind = "start-or-deliver",
                DefinitionId = definitionId,
                DefinitionVersion = definitionVersion,
                StartIdempotencyKey = startKey,
                WorkflowInputContentType = "application/vnd.orcacore.fixed+json;v=1",
                WorkflowInputPayload = input
            }
        };
        var request = new InboxStartOrDeliverAcceptance(
            new InboxAcceptance(envelope, "start-or-deliver-restart-envelope", envelope.OccurredAt),
            definitionId,
            definitionVersion,
            startKey,
            envelope.Route.WorkflowInputContentType,
            [.. input],
            inputFingerprint);
        (await store.AcceptStartOrDeliverAsync(request, TestContext.Current.CancellationToken))
            .Disposition.Should().Be(InboxAcceptanceCommitDisposition.Accepted);

        await using var replacement = await CreateStoreAsync();
        (await replacement.GetStartIntentAsync(startKey, TestContext.Current.CancellationToken))
            .Value.State.Should().Be(InboxStartIntentState.Pending);
        (await replacement.GetByEventIdAsync(eventId, TestContext.Current.CancellationToken))
            .Value.InstanceId.Should().BeNull();

        var instanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        (await replacement.AppendAsync(
            new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(instanceId),
                ExpectedVersion = StreamVersion.Empty,
                StartIdempotencyOperations =
                [
                    new StartIdempotencyWrite(
                        startKey,
                        instanceId,
                        definitionId,
                        definitionVersion,
                        "restart-definition-fingerprint",
                        inputFingerprint)
                ]
            },
            TestContext.Current.CancellationToken)).IsSuccess.Should().BeTrue();

        await using var secondReplacement = await CreateStoreAsync();
        var materialized = await secondReplacement.GetStartIntentAsync(
            startKey,
            TestContext.Current.CancellationToken);
        materialized.Value.State.Should().Be(InboxStartIntentState.Materialized);
        materialized.Value.InstanceId.Should().Be(instanceId);
        (await secondReplacement.GetAsync(instanceId, eventId, TestContext.Current.CancellationToken))
            .Value.Route!.Kind.Should().Be("direct");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StartOrDeliverInbox_DirectStartRaceReattachesEveryRetainedEvent(int acceptanceCount)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var definitionId = DefinitionId.New();
        var definitionVersion = new DefinitionVersion(5);
        var startKey = $"start-race-{Guid.CreateVersion7():N}";
        var input = "race-workflow-input"u8.ToArray();
        var inputFingerprint = Convert.ToHexString(SHA256.HashData(input));
        var firstReadReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReads = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedReads = new ConcurrentQueue<PostgreSqlStartOrDeliverReadContext>();
        var options = new PostgreSqlWorkflowStoreOptions
        {
            AfterStartOrDeliverBindingReadAsync = async (context, token) =>
            {
                if (!string.Equals(context.StartIdempotencyKey, startKey, StringComparison.Ordinal))
                {
                    return;
                }

                observedReads.Enqueue(context);
                firstReadReached.TrySetResult(true);
                await releaseReads.Task.WaitAsync(token).ConfigureAwait(false);
            }
        };
        await using var acceptingStore = new PostgreSqlWorkflowStore(
            container.GetConnectionString(),
            new FixedTimeProvider(MigrationAppliedAt()),
            options);
        await acceptingStore.InitializeAsync(cancellationToken);
        var requests = Enumerable.Range(1, acceptanceCount)
            .Select(index => StartOrDeliverAcceptance(
                EventId.Create(Guid.CreateVersion7().ToString()),
                definitionId,
                definitionVersion,
                startKey,
                input,
                inputFingerprint,
                $"race-event-{index}"))
            .ToArray();
        var acceptTasks = requests
            .Select(request => acceptingStore.AcceptStartOrDeliverAsync(request, cancellationToken))
            .ToArray();

        await firstReadReached.Task.WaitAsync(cancellationToken);
        var instanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var directStartTask = (certificationStore ??
                throw new InvalidOperationException("PostgreSQL certification store is not initialized."))
            .AppendAsync(
                new ProviderCommitBatch
                {
                    StreamId = new WorkflowStreamId(instanceId),
                    ExpectedVersion = StreamVersion.Empty,
                    StartIdempotencyOperations =
                    [
                        new StartIdempotencyWrite(
                            startKey,
                            instanceId,
                            definitionId,
                            definitionVersion,
                            "race-definition-fingerprint",
                            inputFingerprint)
                    ]
                },
                cancellationToken);
        releaseReads.TrySetResult(true);

        var directStart = await directStartTask.WaitAsync(cancellationToken);
        var acceptances = await Task.WhenAll(acceptTasks).WaitAsync(cancellationToken);

        directStart.IsSuccess.Should().BeTrue();
        observedReads.Should().NotBeEmpty();
        observedReads.First().Should().Match<PostgreSqlStartOrDeliverReadContext>(context =>
                !context.HasStartedBinding && !context.HasStartIntent,
            "the first acceptance must own the empty key before the direct start competes for it");
        acceptances.Should().OnlyContain(result =>
            result.Disposition == InboxAcceptanceCommitDisposition.Accepted);
        var intent = await acceptingStore.GetStartIntentAsync(startKey, cancellationToken);
        intent.Value.State.Should().Be(InboxStartIntentState.Materialized);
        intent.Value.InstanceId.Should().Be(instanceId);
        foreach (var request in requests)
        {
            var attached = await acceptingStore.GetAsync(
                instanceId,
                request.Acceptance.Envelope.EventId,
                cancellationToken);
            attached.HasValue.Should().BeTrue(
                "the repairing acceptance must reattach every retained event from the losing interleaving");
            attached.Value.InstanceId.Should().Be(instanceId);
            attached.Value.Route!.Kind.Should().Be("direct");
            attached.Value.State.Should().Be(InboxRecordState.Received);
        }
    }

    [Fact]
    public async Task StartOrDeliverInbox_DirectStartCommitWindowSerializesAcceptanceByKey()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var definitionId = DefinitionId.New();
        var definitionVersion = new DefinitionVersion(6);
        var startKey = $"start-commit-window-{Guid.CreateVersion7():N}";
        var input = "commit-window-workflow-input"u8.ToArray();
        var inputFingerprint = Convert.ToHexString(SHA256.HashData(input));
        var instanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var startReachedCommit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartCommit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startOptions = new PostgreSqlWorkflowStoreOptions
        {
            BeforeCommitAsync = async (context, token) =>
            {
                if (!context.StreamId.InstanceId.Equals(instanceId))
                {
                    return;
                }

                startReachedCommit.TrySetResult(true);
                await releaseStartCommit.Task.WaitAsync(token).ConfigureAwait(false);
            }
        };
        await using var startingStore = new PostgreSqlWorkflowStore(
            container.GetConnectionString(),
            new FixedTimeProvider(MigrationAppliedAt()),
            startOptions);
        await startingStore.InitializeAsync(cancellationToken);

        var acceptanceApplicationName = $"orcacore-start-accept-{Guid.CreateVersion7():N}";
        var acceptingConnectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            ApplicationName = acceptanceApplicationName
        }.ConnectionString;
        var bindingRead = new TaskCompletionSource<PostgreSqlStartOrDeliverReadContext>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptanceOptions = new PostgreSqlWorkflowStoreOptions
        {
            AfterStartOrDeliverBindingReadAsync = (context, _) =>
            {
                if (string.Equals(context.StartIdempotencyKey, startKey, StringComparison.Ordinal))
                {
                    bindingRead.TrySetResult(context);
                }

                return ValueTask.CompletedTask;
            }
        };
        await using var acceptingStore = new PostgreSqlWorkflowStore(
            acceptingConnectionString,
            new FixedTimeProvider(MigrationAppliedAt()),
            acceptanceOptions);
        await acceptingStore.InitializeAsync(cancellationToken);

        var directStartTask = startingStore.AppendAsync(
            new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(instanceId),
                ExpectedVersion = StreamVersion.Empty,
                StartIdempotencyOperations =
                [
                    new StartIdempotencyWrite(
                        startKey,
                        instanceId,
                        definitionId,
                        definitionVersion,
                        "commit-window-definition-fingerprint",
                        inputFingerprint)
                ]
            },
            cancellationToken);
        await startReachedCommit.Task.WaitAsync(cancellationToken);

        var request = StartOrDeliverAcceptance(
            EventId.Create(Guid.CreateVersion7().ToString()),
            definitionId,
            definitionVersion,
            startKey,
            input,
            inputFingerprint,
            "commit-window-event");
        var acceptanceTask = acceptingStore.AcceptStartOrDeliverAsync(request, cancellationToken);
        bool acceptanceWaitedForStart;
        try
        {
            acceptanceWaitedForStart = await WaitForAdvisoryLockOrBindingReadAsync(
                acceptanceApplicationName,
                bindingRead.Task,
                cancellationToken);
        }
        finally
        {
            releaseStartCommit.TrySetResult(true);
        }

        var directStart = await directStartTask.WaitAsync(cancellationToken);
        var acceptance = await acceptanceTask.WaitAsync(cancellationToken);
        var observedRead = await bindingRead.Task.WaitAsync(cancellationToken);

        acceptanceWaitedForStart.Should().BeTrue(
            "acceptance must wait on the same per-key transaction lock while the direct start is uncommitted");
        directStart.IsSuccess.Should().BeTrue();
        observedRead.HasStartedBinding.Should().BeTrue(
            "the binding read must occur after the preceding key-lock holder commits");
        observedRead.HasStartIntent.Should().BeFalse();
        acceptance.Disposition.Should().Be(InboxAcceptanceCommitDisposition.Accepted);
        acceptance.Record!.InstanceId.Should().Be(instanceId);
        acceptance.Record.Route!.Kind.Should().Be("direct");

        var intent = await acceptingStore.GetStartIntentAsync(startKey, cancellationToken);
        intent.Value.State.Should().Be(InboxStartIntentState.Materialized);
        intent.Value.InstanceId.Should().Be(instanceId);
        var attached = await acceptingStore.GetAsync(
            instanceId,
            request.Acceptance.Envelope.EventId,
            cancellationToken);
        attached.HasValue.Should().BeTrue();
        attached.Value.InstanceId.Should().Be(instanceId);
        attached.Value.Route!.Kind.Should().Be("direct");
        attached.Value.State.Should().Be(InboxRecordState.Received);
    }

    [Fact]
    public async Task StartOrDeliverInbox_ProviderConflictsStopAtTheConfiguredAttemptLimit()
    {
        const int retryLimit = 2;
        var attempts = 0;
        var options = new PostgreSqlWorkflowStoreOptions
        {
            StartIntentConflictRetryLimit = retryLimit,
            AfterStartOrDeliverBindingReadAsync = (_, _) =>
            {
                attempts++;
                throw new PostgresException(
                    "simulated start-intent serialization conflict",
                    "ERROR",
                    "ERROR",
                    PostgresErrorCodes.SerializationFailure);
            }
        };
        await using var store = new PostgreSqlWorkflowStore(
            container.GetConnectionString(),
            new FixedTimeProvider(MigrationAppliedAt()),
            options);
        await store.InitializeAsync(TestContext.Current.CancellationToken);
        var request = StartOrDeliverAcceptance(
            EventId.Create(Guid.CreateVersion7().ToString()),
            DefinitionId.New(),
            DefinitionVersion.Initial,
            $"bounded-conflict-{Guid.CreateVersion7():N}",
            "bounded-conflict-input"u8.ToArray(),
            "bounded-conflict-fingerprint",
            "bounded-conflict-event");

        var act = () => store.AcceptStartOrDeliverAsync(
            request,
            TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);
        attempts.Should().Be(retryLimit);
        (await store.GetByEventIdAsync(
                request.Acceptance.Envelope.EventId,
                TestContext.Current.CancellationToken))
            .HasValue.Should().BeFalse();
    }

    [Fact]
    public void ActiveWaitQuery_ImplementsTheVersionAwareProviderOverload()
    {
        var projectionStore = certificationStore ??
            throw new InvalidOperationException("PostgreSQL certification store is not initialized.");

        projectionStore.GetType().GetMethod(
                nameof(IWorkflowProjectionStore.FindActiveWaitsAsync),
                [
                    typeof(DefinitionId),
                    typeof(EventName),
                    typeof(EventContractVersion),
                    typeof(CorrelationId),
                    typeof(CancellationToken)
                ])
            .Should().NotBeNull(
                "the PostgreSQL provider must push version identity into its indexed SQL query");
    }


    [Fact]
    public async Task Issue86_RejectsTheEarlierJournalWithoutModifyingItsPendingRoute()
    {
        const string previousDigest = "09b689c3886cfebc4be682c404f27104721eda4a893e0bb65e64146e61f8f000";
        var token = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(token);
        await using var create = new NpgsqlCommand("create schema previous; set search_path to previous", connection);
        await create.ExecuteNonQueryAsync(token);
        var journal = PostgreSqlWorkflowStoreMigrations.Journal;
        await using var seed = new NpgsqlCommand(journal.EnsureJournalSql + "; " + """
            insert into orcacore_schema_migrations (migration_id, content_hash, applied_at)
                values ('001_initial', @digest, now());
            create table orcacore_inbox_routes (route_key text primary key, revision bigint not null);
            insert into orcacore_inbox_routes values ('old-route', 72);
            """, connection);
        seed.Parameters.AddWithValue("digest", previousDigest);
        await seed.ExecuteNonQueryAsync(token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            global::OrcaCore.Providers.PostgreSql.Internal.RelationalMigrationRunner.ApplyAsync(
                connection, journal, PostgreSqlWorkflowStoreMigrations.All, token));
        Assert.Contains("content has changed", error.Message, StringComparison.Ordinal);
        await using var read = new NpgsqlCommand(
            """
            select revision from orcacore_inbox_routes where route_key='old-route'
                and (select content_hash from orcacore_schema_migrations) = @digest
                and to_regclass('previous.orcacore_inbox') is null
            """, connection);
        read.Parameters.AddWithValue("digest", previousDigest);
        Assert.Equal(72L, await read.ExecuteScalarAsync(token));
    }

    [Fact]
    public async Task InitializeAsync_AppliesRelationalSqlMigrations()
    {
        var initialMigrationId = await ScalarAsync<string>(
            "select migration_id from orcacore_schema_migrations where migration_id = @migration_id;",
            "001_initial");
        var migrationCount = await ScalarAsync<long>(
            "select count(*) from orcacore_schema_migrations;");
        var migrationContentHash = await ScalarAsync<string>(
            "select content_hash from orcacore_schema_migrations where migration_id = @migration_id;",
            "001_initial");
        var inboxDeliverySequence = await ScalarAsync<string>(
            "select pg_get_serial_sequence('orcacore_inbox', 'acceptance_sequence');");

        initialMigrationId.Should().Be("001_initial");
        migrationCount.Should().Be(1,
            "the unreleased provider must create its complete schema without compatibility migrations");
        PostgreSqlWorkflowStoreMigrations.All.Should().ContainSingle()
            .Which.MigrationId.Should().Be("001_initial");
        migrationContentHash.Should().Be(
            PostgreSqlWorkflowStoreMigrations.All.Single().ContentHash,
            "the journal must identify the exact canonical migration content, not only its reused id");
        inboxDeliverySequence.Should().EndWith("orcacore_inbox_delivery_sequence",
            "dropping the owning inbox table must also remove its greenfield delivery sequence");
    }

    [Fact]
    public void InitialMigration_DefinesTheCompleteSchemaWithoutCompatibilityAlterTables()
    {
        var initial = PostgreSqlWorkflowStoreMigrations.All
            .Single(migration => migration.MigrationId == "001_initial")
            .Sql;

        foreach (var column in new[]
                 {
                     "last_active_at",
                     "is_stuck",
                     "stuck_detected_at"
                 })
        {
            initial.Should().Contain(column, "every current operational column belongs in the first-create table");
        }

        initial.Should().Contain("create table if not exists orcacore_stream_heads",
            "stream-only artifacts need an incrementally maintained pressure projection");
        initial.Should().NotContain("has_stuck_step");
        initial.Should().NotContain("stuck_step_path");
        initial.Should().NotContain("alter table", "the greenfield schema has no upgrade DDL");
    }

    [Fact]
    public async Task InitializeAsync_RejectsARewrittenAppliedMigration()
    {
        var originalHash = await ScalarAsync<string>(
            "select content_hash from orcacore_schema_migrations where migration_id = @migration_id;",
            "001_initial");
        await SetMigrationContentHashAsync("rewritten-content");
        try
        {
            await using var restarted = new PostgreSqlWorkflowStore(
                container.GetConnectionString(),
                new FixedTimeProvider(MigrationAppliedAt()));

            var act = () => restarted.InitializeAsync(TestContext.Current.CancellationToken);

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*001_initial*content*changed*");
        }
        finally
        {
            await SetMigrationContentHashAsync(originalHash);
        }
    }

    [Fact]
    public async Task InitializeAsync_UsesTimeProviderForMigrationJournalTimestamps()
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            """
            select count(*)
            from orcacore_schema_migrations
            where applied_at = @applied_at;
            """,
            connection);
        command.Parameters.AddWithValue("applied_at", MigrationAppliedAt());

        var count = (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken)
            ?? throw new InvalidOperationException());

        count.Should().BeGreaterThan(0);
    }

    [Fact]
    [Trait("AC", "AC-305")]
    public async Task PostgreSql_DuplicateEventsBeforeAndAfterRestartDedup()
    {
        var eventId = EventIdValue(100);
        var instanceId = InstanceIdValue(1);
        await using (var store = await CreateStoreAsync())
        {
            await store.AppendAsync(
                Batch(
                    instanceId,
                    StreamVersion.Empty,
                    inbox:
                    [
                        new InboxWrite(eventId, InboxRecordState.Applied)
                        {
                            EnvelopeFingerprint = "postgres-envelope"
                        }
                    ]),
                TestContext.Current.CancellationToken);
        }

        await using var restarted = await CreateStoreAsync();
        var inbox = await restarted.GetAsync(
            instanceId,
            eventId,
            TestContext.Current.CancellationToken);
        await restarted.AppendAsync(
            Batch(
                instanceId,
                new StreamVersion(1),
                inbox: [new InboxWrite(eventId, InboxRecordState.Received)]),
            TestContext.Current.CancellationToken);
        var afterDuplicate = await restarted.GetAsync(
            instanceId,
            eventId,
            TestContext.Current.CancellationToken);

        inbox.Value.EnvelopeFingerprint.Should().Be("postgres-envelope");
        inbox.Value.State.Should().Be(InboxRecordState.Applied);
        afterDuplicate.Value.EnvelopeFingerprint.Should().Be("postgres-envelope");
        afterDuplicate.Value.State.Should().Be(InboxRecordState.Applied);
    }

    [Fact]
    [Trait("AC", "AC-311")]
    public async Task PostgreSql_StartIdempotencyPersistsAcrossRestart()
    {
        var instanceId = InstanceIdValue(901);
        const string IdempotencyKey = "order-901";
        await using (var store = await CreateStoreAsync())
        {
            await store.AppendAsync(
                new ProviderCommitBatch
                {
                    StreamId = new WorkflowStreamId(instanceId),
                    ExpectedVersion = StreamVersion.Empty,
                    Events = [StartEvent(instanceId)],
                    StartIdempotencyOperations =
                    [
                        new StartIdempotencyWrite(
                            IdempotencyKey,
                            instanceId,
                            DefinitionIdValue(1),
                            DefinitionVersion.Initial,
                            "definition-fingerprint-1",
                            "input-fingerprint-1")
                    ]
                },
                TestContext.Current.CancellationToken);
        }

        await using var restarted = await CreateStoreAsync();
        var idempotencyStore = (IWorkflowStartIdempotencyStore)restarted;
        var existing = await idempotencyStore.GetStartedAsync(
            IdempotencyKey,
            TestContext.Current.CancellationToken);

        existing.HasValue.Should().BeTrue();
        existing.Value.InstanceId.Should().Be(instanceId);
        existing.Value.DefinitionId.Should().Be(DefinitionIdValue(1));
        existing.Value.DefinitionVersion.Should().Be(DefinitionVersion.Initial);
        existing.Value.DefinitionFingerprint.Should().Be("definition-fingerprint-1");
        existing.Value.InputFingerprint.Should().Be("input-fingerprint-1");
    }

    [Fact]
    [Trait("AC", "AC-311")]
    public async Task PostgreSql_DuplicateStartIdempotencyKey_RollsBackAppend()
    {
        const string IdempotencyKey = "order-duplicate";
        var firstInstanceId = InstanceIdValue(902);
        var duplicateInstanceId = InstanceIdValue(903);
        await using var store = await CreateStoreAsync();
        var first = await store.AppendAsync(
            new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(firstInstanceId),
                ExpectedVersion = StreamVersion.Empty,
                Events = [StartEvent(firstInstanceId)],
                StartIdempotencyOperations =
                [
                    new StartIdempotencyWrite(
                        IdempotencyKey,
                        firstInstanceId,
                        DefinitionIdValue(1),
                        DefinitionVersion.Initial,
                        "definition-fingerprint-1",
                        "input-fingerprint-1")
                ]
            },
            TestContext.Current.CancellationToken);

        var duplicate = await store.AppendAsync(
            new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(duplicateInstanceId),
                ExpectedVersion = StreamVersion.Empty,
                Events = [StartEvent(duplicateInstanceId)],
                StartIdempotencyOperations =
                [
                    new StartIdempotencyWrite(
                        IdempotencyKey,
                        duplicateInstanceId,
                        DefinitionIdValue(2),
                        new DefinitionVersion(2),
                        "definition-fingerprint-2",
                        "input-fingerprint-2")
                ]
            },
            TestContext.Current.CancellationToken);
        var duplicateTail = await store.LoadTailAsync(
            new WorkflowStreamId(duplicateInstanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);
        var existing = await ((IWorkflowStartIdempotencyStore)store).GetStartedAsync(
            IdempotencyKey,
            TestContext.Current.CancellationToken);

        first.IsSuccess.Should().BeTrue();
        duplicate.IsFailure.Should().BeTrue();
        duplicateTail.Should().BeEmpty();
        existing.Value.InstanceId.Should().Be(firstInstanceId);
    }

    [Fact]
    [Trait("AC", "AC-310")]
    public async Task PostgreSql_OutboxDispatchesOnlyCommittedRecords()
    {
        var store = await CreateStoreAsync();
        var outboxRecordId = OutboxRecordIdValue(10);

        await store.AppendAsync(
            Batch(InstanceIdValue(1), new StreamVersion(1), outbox: [new OutboxWrite(outboxRecordId, "status", [1])]),
            TestContext.Current.CancellationToken);
        var claimed = await store.ClaimAsync(10, TestContext.Current.CancellationToken);

        claimed.Should().BeEmpty();
    }

    [Fact]
    [Trait("AC", "AC-309")]
    public async Task PostgreSql_ExpectedVersionConflict_ReportsActualVersion()
    {
        var store = await CreateStoreAsync();
        var instanceId = InstanceIdValue(50);
        await store.AppendAsync(
            Batch(instanceId, StreamVersion.Empty),
            TestContext.Current.CancellationToken);

        var conflict = await store.AppendAsync(
            Batch(instanceId, StreamVersion.Empty),
            TestContext.Current.CancellationToken);

        conflict.IsFailure.Should().BeTrue();
        conflict.Error.Message.Should().Contain("actual stream version is '1'");
    }

    [Fact]
    [Trait("AC", "EV-050")]
    public async Task PostgreSql_AppendBatch_CommitsTimerScheduleAtomically()
    {
        var store = await CreateStoreAsync();
        var instanceId = InstanceIdValue(51);
        var timer = new TimerScheduleRequest
        {
            TimerId = TimerIdValue(51),
            InstanceId = instanceId,
            CommandId = CommandIdValue(51),
            FireAt = Timestamp(10),
            WakeupName = "approval-timeout"
        };

        await store.AppendAsync(
            Batch(instanceId, StreamVersion.Empty) with { TimerSchedules = [timer] },
            TestContext.Current.CancellationToken);
        var claimed = await TimerSchedulerCertificationTests.ClaimForCertificationAsync(store, TestContext.Current.CancellationToken);

        claimed.Should().ContainSingle()
            .Which.Command.TimerId.Should().Be(timer.TimerId);
    }

    [Fact]
    [Trait("AC", "EV-050")]
    public async Task PostgreSql_AppendBatch_WhenCommitFails_DoesNotLeaveTimerSchedule()
    {
        var store = await CreateStoreAsync();
        var instanceId = InstanceIdValue(52);
        var timer = new TimerScheduleRequest
        {
            TimerId = TimerIdValue(52),
            InstanceId = instanceId,
            CommandId = CommandIdValue(52),
            FireAt = Timestamp(10),
            WakeupName = "approval-timeout"
        };

        await store.AppendAsync(
            Batch(instanceId, new StreamVersion(1)) with { TimerSchedules = [timer] },
            TestContext.Current.CancellationToken);
        var claimed = await TimerSchedulerCertificationTests.ClaimForCertificationAsync(store, TestContext.Current.CancellationToken);

        claimed.Should().BeEmpty();
    }

    [Fact]
    [Trait("AC", "DU-071")]
    public async Task PostgreSql_AppendHistoryProjection_PersistsHistoryRow()
    {
        var store = await CreateStoreAsync();
        var instanceId = InstanceIdValue(53);
        await store.ApplyAsync(
            [
                new ProjectionWrite(instanceId, ProjectionOperationKind.AppendHistory)
                {
                    History = new ProjectionHistoryWrite(GuidValue(53), Timestamp(11), "operator-note", """{"message":"created"}""")
                }
            ],
            TestContext.Current.CancellationToken);

        var count = await ScalarAsync<long>(
            "select count(*) from orcacore_history_projections where instance_id = @instance_id;",
            instanceId);

        count.Should().Be(1);
    }

    [Fact]
    [Trait("AC", "DU-070")]
    public async Task PostgreSql_GetAsync_UsesTheExactInstanceIdentity()
    {
        var store = await CreateStoreAsync();
        var instanceId = InstanceIdValue(54);
        var otherInstanceId = InstanceIdValue(154);
        await store.ApplyAsync(
            [
                new ProjectionWrite(instanceId, ProjectionOperationKind.UpsertSummary)
                {
                    InstanceSnapshot = RunningSnapshot(instanceId)
                },
                new ProjectionWrite(otherInstanceId, ProjectionOperationKind.UpsertSummary)
                {
                    InstanceSnapshot = RunningSnapshot(otherInstanceId)
                }
            ],
            TestContext.Current.CancellationToken);

        var snapshot = await store.GetAsync(
            instanceId,
            TestContext.Current.CancellationToken);

        snapshot.Value.InstanceId.Should().Be(instanceId);
    }

    [Fact]
    public async Task PostgreSql_ClaimDueAsync_LeasesTimerRowsUntilCompleted()
    {
        var store = await CreateStoreAsync();
        var request = new TimerScheduleRequest
        {
            TimerId = TimerIdValue(55),
            InstanceId = InstanceIdValue(55),
            CommandId = CommandIdValue(55),
            FireAt = Timestamp(10),
            WakeupName = "approval-timeout"
        };
        await store.AppendAsync(Batch(request.InstanceId, StreamVersion.Empty) with { TimerSchedules = [request] },
            TestContext.Current.CancellationToken);

        var claimed = await TimerSchedulerCertificationTests.ClaimForCertificationAsync(store, TestContext.Current.CancellationToken);
        var leasedCount = await ScalarAsync<long>(
            "select count(*) from orcacore_timers where timer_id = @instance_id;",
            InstanceId.Parse(request.TimerId.Value.ToString()));
        var secondClaim = await TimerSchedulerCertificationTests.ClaimForCertificationAsync(store, TestContext.Current.CancellationToken);

        Assert.True(await claimed.Single().CompleteAsync(TestContext.Current.CancellationToken));
        var completedCount = await ScalarAsync<long>(
            "select count(*) from orcacore_timers where timer_id = @instance_id;",
            InstanceId.Parse(request.TimerId.Value.ToString()));

        claimed.Should().ContainSingle()
            .Which.Command.TimerId.Should().Be(request.TimerId);
        leasedCount.Should().Be(1);
        secondClaim.Should().BeEmpty();
        completedCount.Should().Be(0);
    }

    [Fact]
    [Trait("AC", "AC-314")]
    public async Task PostgreSql_PurgeNeverRemovesActiveInstancesOrClaimedOutbox()
    {
        var activeInstanceId = InstanceIdValue(1);
        var claimedInstanceId = InstanceIdValue(2);
        var outboxRecordId = OutboxRecordIdValue(20);
        var store = await CreateStoreAsync();
        await store.AppendAsync(
            Batch(activeInstanceId, StreamVersion.Empty, projection: RunningSnapshot(activeInstanceId)),
            TestContext.Current.CancellationToken);
        await store.AppendAsync(
            Batch(
                claimedInstanceId,
                StreamVersion.Empty,
                projection: CompletedSnapshot(claimedInstanceId),
                outbox: [new OutboxWrite(outboxRecordId, "status", [1])]),
            TestContext.Current.CancellationToken);
        await store.ClaimAsync(1, TestContext.Current.CancellationToken);

        var activePurge = await store.PurgeForRetentionAsync(
            activeInstanceId,
            TestContext.Current.CancellationToken);
        var claimedPurge = await store.PurgeForRetentionAsync(
            claimedInstanceId,
            TestContext.Current.CancellationToken);
        var activeTail = await store.LoadTailAsync(
            new WorkflowStreamId(activeInstanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);
        var claimedOutbox = await store.GetStateAsync(outboxRecordId, TestContext.Current.CancellationToken);

        activePurge.Purged.Should().BeFalse();
        claimedPurge.Purged.Should().BeFalse();
        activeTail.Should().ContainSingle();
        claimedOutbox.Value.Should().Be(OutboxRecordState.Claimed);
    }

    [Fact]
    public async Task OutboxClaim_ConcurrentWorkers_DoNotClaimSameRecord()
    {
        var store = await CreateStoreAsync();
        var outboxRecordId = OutboxRecordIdValue(30);
        await store.AppendAsync(
            Batch(InstanceIdValue(1), StreamVersion.Empty, outbox: [new OutboxWrite(outboxRecordId, "status", [1])]),
            TestContext.Current.CancellationToken);

        var first = store.ClaimAsync(1, TestContext.Current.CancellationToken);
        var second = store.ClaimAsync(1, TestContext.Current.CancellationToken);
        var claimed = (await Task.WhenAll(first, second).WaitAsync(TestContext.Current.CancellationToken))
            .SelectMany(records => records)
            .ToArray();

        claimed.Should().ContainSingle()
            .Which.OutboxRecordId.Should().Be(outboxRecordId);
    }

    [Fact]
    public async Task ProjectionQuery_ByWaitCorrelation_ReturnsColdInstances()
    {
        var instanceId = InstanceIdValue(1);
        var store = await CreateStoreAsync();
        await store.AppendAsync(
            Batch(instanceId, StreamVersion.Empty, projection: WaitingSnapshot(instanceId)),
            TestContext.Current.CancellationToken);

        var results = await store.FindActiveWaitsAsync(
            definitionId: null,
            EventName.Create("Approved"),
            CorrelationId.Create("order-1"),
            TestContext.Current.CancellationToken);

        results.Should().ContainSingle()
            .Which.InstanceId.Should().Be(instanceId);
    }

    [Fact]
    [Trait("AC", "AC-314")]
    public async Task PostgreSql_CurrentWorkflowEventsAndSummaryProjectionRoundTrip()
    {
        var instanceId = InstanceIdValue(1);
        var store = await CreateStoreAsync();
        await store.AppendAsync(
            new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(instanceId),
                ExpectedVersion = StreamVersion.Empty,
                Events =
                [
                    StartEvent(instanceId),
                    new WorkflowStepCompletedEvent
                    {
                        EventId = EventIdValue(101),
                        InstanceId = instanceId,
                        CommandId = CommandIdValue(2),
                        CausationId = CausationIdValue(2),
                        OccurredAt = Timestamp(2),
                        StepPath = "root/1"
                    }
                ],
                ProjectionOperations =
                [
                    new ProjectionWrite(instanceId, ProjectionOperationKind.UpsertSummary)
                    {
                        InstanceSnapshot = CompletedSnapshot(instanceId)
                    }
                ]
            },
            TestContext.Current.CancellationToken);

        var tail = await store.LoadTailAsync(
            new WorkflowStreamId(instanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);
        var projection = await store.GetAsync(
            instanceId,
            TestContext.Current.CancellationToken);

        tail.OfType<WorkflowStepCompletedEvent>().Should().ContainSingle()
            .Which.StepPath.Should().Be("root/1");
        projection.Value.Status.Should().Be(WorkflowInstanceStatus.Completed);
    }

    private async Task<PostgreSqlWorkflowStore> CreateStoreAsync()
    {
        var store = new PostgreSqlWorkflowStore(container.GetConnectionString());
        await store.InitializeAsync(TestContext.Current.CancellationToken);
        return store;
    }

    private async Task<bool> WaitForAdvisoryLockOrBindingReadAsync(
        string applicationName,
        Task bindingRead,
        CancellationToken cancellationToken)
    {
        const string lockWaitEventType = "Lock";
        const string advisoryLockWaitEvent = "advisory";
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            select exists (
                select 1
                from pg_stat_activity
                where application_name = @application_name
                  and wait_event_type = @wait_event_type
                  and wait_event = @wait_event);
            """,
            connection);
        command.Parameters.AddWithValue("application_name", applicationName);
        command.Parameters.AddWithValue("wait_event_type", lockWaitEventType);
        command.Parameters.AddWithValue("wait_event", advisoryLockWaitEvent);

        while (!bindingRead.IsCompleted)
        {
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false))
            {
                return true;
            }

            await Task.Yield();
        }

        return false;
    }

    private async Task<bool> WaitForLockOrCompletionAsync(
        string applicationName,
        string writerName,
        Task competingOperation,
        CancellationToken cancellationToken)
    {
        const string lockWaitEventType = "Lock";
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            select exists (
                select 1
                from pg_stat_activity waiting
                join pg_stat_activity writer on writer.pid = any(pg_blocking_pids(waiting.pid))
                where waiting.application_name = @application_name
                  and waiting.wait_event_type = @wait_event_type
                  and writer.application_name = @writer_name);
            """,
            connection);
        command.Parameters.AddWithValue("application_name", applicationName);
        command.Parameters.AddWithValue("wait_event_type", lockWaitEventType);
        command.Parameters.AddWithValue("writer_name", writerName);

        while (!competingOperation.IsCompleted)
        {
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false))
            {
                return true;
            }

            await Task.Yield();
        }

        return false;
    }

    private async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) ??
            throw new InvalidOperationException());
    }

    private async Task<T> ScalarAsync<T>(string sql, InstanceId instanceId)
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("instance_id", instanceId.Value);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) ?? throw new InvalidOperationException());
    }

    private async Task<T> ScalarAsync<T>(string sql, string migrationId)
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("migration_id", migrationId);
        return (T)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken) ?? throw new InvalidOperationException());
    }

    private async Task ExecuteAsync(string sql, InstanceId instanceId)
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("instance_id", instanceId.Value);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private async Task SetMigrationContentHashAsync(string contentHash)
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            "update orcacore_schema_migrations set content_hash = @content_hash where migration_id = '001_initial';",
            connection);
        command.Parameters.AddWithValue("content_hash", contentHash);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private static ProviderCommitBatch Batch(
        InstanceId instanceId,
        StreamVersion expectedVersion,
        IReadOnlyList<InboxWrite>? inbox = null,
        IReadOnlyList<OutboxWrite>? outbox = null,
        ProjectionWorkflowInstanceSnapshot? projection = null)
    {
        return new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(instanceId),
            ExpectedVersion = expectedVersion,
            Events = [StartEvent(instanceId)],
            InboxOperations = inbox ?? [],
            OutboxRecords = outbox ?? [],
            ProjectionOperations = projection is null
                ? []
                : [new ProjectionWrite(instanceId, ProjectionOperationKind.UpsertSummary)
                {
                    InstanceSnapshot = projection
                }]
        };
    }

    private static ProjectionWorkflowInstanceSnapshot RunningSnapshot(InstanceId instanceId)
    {
        return Snapshot(instanceId, WorkflowStatus.Running);
    }

    private static ProjectionWrite FanoutSnapshot(
        InstanceId instanceId,
        DefinitionId definitionId,
        DefinitionVersion definitionVersion) =>
        new(instanceId, ProjectionOperationKind.UpsertSummary)
        {
            InstanceSnapshot = new ProjectionWorkflowInstanceSnapshot
            {
                InstanceId = instanceId,
                RootInstanceId = instanceId,
                DefinitionId = definitionId,
                DefinitionVersion = definitionVersion,
                Status = WorkflowStatus.Running,
                CreatedAt = MigrationAppliedAt(),
                UpdatedAt = MigrationAppliedAt()
            }
        };

    private static InboxStartOrDeliverAcceptance StartOrDeliverAcceptance(
        EventId eventId,
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        string startKey,
        byte[] input,
        string inputFingerprint,
        string eventPayload)
    {
        var envelope = new DurableEventEnvelope
        {
            EventId = eventId,
            EventName = "start-or-deliver-race",
            EventContractVersion = 1,
            CorrelationId = CorrelationId.Create("start-or-deliver-race"),
            OccurredAt = MigrationAppliedAt(),
            PayloadContentType = "application/vnd.orcacore.fixed+json;v=1",
            Payload = Encoding.UTF8.GetBytes(eventPayload),
            Route = new DurableEventRouteEnvelope
            {
                Kind = "start-or-deliver",
                DefinitionId = definitionId,
                DefinitionVersion = definitionVersion,
                StartIdempotencyKey = startKey,
                WorkflowInputContentType = "application/vnd.orcacore.fixed+json;v=1",
                WorkflowInputPayload = [.. input]
            }
        };
        return new InboxStartOrDeliverAcceptance(
            new InboxAcceptance(envelope, $"race-envelope-{eventId.Value}", envelope.OccurredAt),
            definitionId,
            definitionVersion,
            startKey,
            envelope.Route.WorkflowInputContentType,
            [.. input],
            inputFingerprint);
    }

    private static ProjectionWorkflowInstanceSnapshot CompletedSnapshot(InstanceId instanceId)
    {
        return Snapshot(instanceId, WorkflowStatus.Completed);
    }

    private static ProjectionWorkflowInstanceSnapshot WaitingSnapshot(InstanceId instanceId)
    {
        return Snapshot(instanceId, WorkflowStatus.Waiting) with
        {
            ActiveWaits =
            [
                new ProjectionActiveWaitSnapshot
                {
                    WaitId = WaitIdValue(1),
                    EventName = "Approved",
                    CorrelationId = CorrelationId.Create("order-1"),
                    RegisteredAt = Timestamp(2),
                    Status = "Active",
                    Mode = "Resident"
                }
            ]
        };
    }

    private static ProjectionWorkflowInstanceSnapshot Snapshot(InstanceId instanceId, WorkflowStatus status)
    {
        return new ProjectionWorkflowInstanceSnapshot
        {
            InstanceId = instanceId,
            DefinitionId = DefinitionIdValue(1),
            DefinitionVersion = DefinitionVersion.Initial,
            Status = status,
            CreatedAt = Timestamp(1),
            UpdatedAt = Timestamp(2)
        };
    }

    private static WorkflowStartedEvent StartEvent(InstanceId instanceId)
    {
        return new WorkflowStartedEvent
        {
            EventId = EventId.Create(Guid.CreateVersion7().ToString()),
            InstanceId = instanceId,
            CommandId = CommandIdValue(1),
            CausationId = CausationIdValue(1),
            OccurredAt = Timestamp(1),
            DefinitionId = DefinitionIdValue(1),
            DefinitionVersion = DefinitionVersion.Initial
        };
    }

    private static DateTimeOffset Timestamp(int seconds)
    {
        return new DateTimeOffset(2026, 7, 2, 15, 0, seconds, TimeSpan.Zero);
    }

    private static DateTimeOffset MigrationAppliedAt()
    {
        return new DateTimeOffset(2026, 7, 4, 11, 30, 0, TimeSpan.Zero);
    }

    private static InstanceId InstanceIdValue(int value)
    {
        return InstanceId.Parse(GuidValue(value).ToString());
    }

    private static EventId EventIdValue(int value)
    {
        return EventId.Create(GuidValue(value).ToString());
    }

    private static CommandId CommandIdValue(int value)
    {
        return new CommandId(GuidValue(value));
    }

    private static CausationId CausationIdValue(int value)
    {
        return new CausationId(GuidValue(value));
    }

    private static DefinitionId DefinitionIdValue(int value)
    {
        return DefinitionId.Parse(GuidValue(value).ToString());
    }

    private static OutboxRecordId OutboxRecordIdValue(int value)
    {
        return new OutboxRecordId(GuidValue(value));
    }

    private static WaitId WaitIdValue(int value)
    {
        return WaitId.Parse(GuidValue(value).ToString());
    }

    private static TimerId TimerIdValue(int value)
    {
        return new TimerId(GuidValue(value));
    }

    private sealed class PostgreSqlProviderCertificationFixture(PostgreSqlWorkflowStore store)
        : IProviderCertificationFixture
    {
        public IWorkflowEventStore EventStore => store;

        public IWorkflowInboxStore InboxStore => store;

        public IWorkflowStartIdempotencyStore StartIdempotencyStore => store;

        public IWorkflowOutboxStore OutboxStore => store;

        public IWorkflowProjectionStore ProjectionStore => store;
    }

    private static Guid GuidValue(int value)
    {
        return Guid.Parse($"00000000-0000-0000-0000-{value:000000000000}");
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return utcNow;
        }
    }
}
