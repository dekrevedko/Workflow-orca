using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.ProviderCertification;
using Xunit;
#if !ORCACORE_POSTGRESQL_DAG_STORE
using OrcaCore.Abstractions.Durable;
using OrcaCore.Providers.SqlServer.Internal;
#endif

#if ORCACORE_POSTGRESQL_DAG_STORE
namespace OrcaCore.Providers.PostgreSql.Tests;
#else
namespace OrcaCore.Providers.SqlServer.Tests;
#endif

public sealed partial class DagRunSqlVerificationTests
{
#if !ORCACORE_POSTGRESQL_DAG_STORE
    [Fact]
    public async Task ColdDagLeases_DistinctMissingRunsDoNotShareARangeOrWorkflowLock()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(Schema), TimeProvider.System);
        var pinned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        store.DagTransactionClock.TestUtcNow = () =>
        {
            pinned.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15), Token)) throw new TimeoutException();
            return DateTimeOffset.UtcNow;
        };

        static DagRunLeaseRequestV1 Request() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            DagRunLeasePurposeV1.Admission, null, TimeSpan.FromSeconds(5));
        var first = Task.Run(() => store.AcquireDagRunLeaseAsync(Request(), Token), Token);
        try
        {
            await pinned.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var second = await peer.AcquireDagRunLeaseAsync(Request(), Token).WaitAsync(TimeSpan.FromSeconds(4), Token);
            Assert.Equal(DagRunLeaseOutcomeV1.NotFound, second.Outcome);
        }
        finally
        {
            release.Set();
            Assert.Equal(DagRunLeaseOutcomeV1.NotFound, (await first).Outcome);
        }
    }

    [Theory]
    [InlineData("worker")]
    [InlineData("ordinal")]
    [InlineData("acceptance")]
    public async Task Repair_RejectsChangesInSequencePositionsEvenWithoutNewWork(string counter)
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var before = await Live.PrepareAsync(Pin(target), backup, true, Token);
        Assert.NotNull(before.Plan);
        await using var connection = Connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = counter switch
        {
            "worker" => $"select next value for {Schema}.orcacore_worker_turn",
            "ordinal" => $"dbcc checkident ('{Schema}.orcacore_workflow_records', reseed, 90071) with no_infomsgs",
            _ => $"update {Schema}.orcacore_acceptance set high_water=high_water+1"
        };
        await command.ExecuteNonQueryAsync(Token);
        var result = await Live.RepairAsync(Pin(target), backup, true, before.Plan, Token);
        Assert.Equal("operational-evidence", result.Reason);
        Assert.Null(result.Plan);
        Assert.Equal("checkpoint-and-nodes", (await VerifyAsync(target)).Reason);
    }

    [Fact]
    public async Task Repair_RefusesAnUntrackedProviderSequenceEvenIfEmpty()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var backup = Backup(await RestoreCopyAsync());
        await using var connection = Connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"create sequence {Schema}.orcacore_extra as int start with 1";
        await command.ExecuteNonQueryAsync(Token);
        Assert.Null((await Live.PrepareAsync(Pin(target), backup, true, Token)).Plan);
    }

    [Fact]
    public async Task Repair_RejectsLiveOutboxClaimsEvenWhenBothCopiesAgree()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var wake = Assert.Single(await store.ClaimAsync(new OutboxClaimRequest(1, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including("dag-run-ready-v1") }, Token));
        Assert.Equal(target.Run, wake.DagRunOwner);
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var report = await Live.PrepareAsync(Pin(target), backup, true, Token);
        Assert.Equal("inconsistent-duties", report.Reason);
        Assert.Null(report.Plan);
        Assert.True(await store.ReleaseAsync(wake.OutboxRecordId, wake.DispatchAttempt, Token));
    }

    [Theory]
    [InlineData("application", true)]
    [InlineData("dag-run-ready-v1", false)]
    public async Task Repair_AfterLateSettlementRetainsRetiredClaimsAndRequiresResolvedRunDuties(
        string kind, bool unrelated)
    {
        await DagRunCertification.CrossAggregateIdentityAsync(store, store, Token);
        var target = await ReadTargetAsync();
        InstanceOwnerTests.AdvanceClaimClock(store, TimeSpan.FromMinutes(5));
        var request = new OutboxClaimRequest(1, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including(kind) };
        var claim = Assert.Single(await store.ClaimAsync(request, Token));
        Assert.Equal(unrelated, claim.DagRunOwner != target.Run);
        var active = await Live.PrepareAsync(Pin(target), Backup(await RestoreCopyAsync()), true, Token);
        Assert.Equal("inconsistent-duties", active.Reason);
        Assert.Null(active.Plan);

        // Late settlement clears only the expiry. Even after rollback, the old attempt has
        // no usable lease. A selected run's duty still has an unresolved Claimed state.
        InstanceOwnerTests.AdvanceClaimClock(store, TimeSpan.FromMinutes(2));
        Assert.False(await store.ReleaseAsync(claim.OutboxRecordId, claim.DispatchAttempt, Token));
        InstanceOwnerTests.AdvanceClaimClock(store, TimeSpan.FromMinutes(-2));
        Assert.False(await store.MarkAsync(claim.OutboxRecordId, claim.DispatchAttempt, OutboxRecordState.Dispatched, Token));
        Assert.Equal(OutboxRecordState.Claimed, (await store.GetStateAsync(claim.OutboxRecordId, Token)).Value);
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var report = await Live.PrepareAsync(Pin(target), backup, true, Token);
        if (!unrelated)
        {
            Assert.Equal("inconsistent-duties", report.Reason);
            Assert.Null(report.Plan);
            return;
        }

        Assert.Equal("checkpoint-and-nodes", report.Reason);
        var repaired = await Live.RepairAsync(Pin(target), backup, true, Assert.IsType<string>(report.Plan), Token);
        Assert.Equal("repaired", repaired.Reason);
        Assert.False(await store.ReleaseAsync(claim.OutboxRecordId, claim.DispatchAttempt, Token));
        var reclaimed = Assert.Single(await store.ClaimAsync(request, Token));
        Assert.Equal(claim.OutboxRecordId, reclaimed.OutboxRecordId);
        Assert.Equal(claim.DispatchAttempt + 1, reclaimed.DispatchAttempt);
    }

    [Fact]
    public async Task Repair_RefusesContradictoryTypedDutiesEvenWhenBothCopiesAgree()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        await ChangeAsync(target, $"update {Schema}.orcacore_workflow_records set recipient_id=newid() " +
            "where family='outbox' and lane='dag-run-ready-v1' and instance_id=@id");
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var report = await Live.PrepareAsync(Pin(target), backup, true, Token);
        Assert.Null(report.Plan);
        Assert.Equal("checkpoint-and-nodes", (await VerifyAsync(target)).Reason);
    }

    [Fact]
    public async Task Repair_RequiresQuiescenceOfUnrelatedTypedTimerClaims()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var id = InstanceId.Parse(Guid.NewGuid().ToString("D"));
        var timer = new TimerScheduleRequest
        {
            TimerId = TimerId.New(), InstanceId = id, CommandId = CommandId.New(),
            FireAt = DateTimeOffset.UnixEpoch, WakeupName = "repair"
        };
        var append = await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty,
            Events = [new WorkflowStartedEvent
            {
                EventId = EventId.Create(Guid.NewGuid().ToString("N")), InstanceId = id, CommandId = CommandId.New(),
                CausationId = CausationId.New(), OccurredAt = DateTimeOffset.UtcNow,
                DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
            }],
            TimerSchedules = [timer]
        }, Token);
        Assert.True(append.IsSuccess);
        // The DB-clock check runs after the protected backup is copied. Keep a live claim
        // regardless of the time needed to copy the fixture on slower storage.
        InstanceOwnerTests.AdvanceClaimClock(store, TimeSpan.FromMinutes(5));
        var claim = Assert.Single(await TimerSchedulerCertificationTests.ClaimForCertificationAsync(store, Token));
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var report = await Live.PrepareAsync(Pin(target), backup, true, Token);
        Assert.Equal("inconsistent-duties", report.Reason);
        Assert.Null(report.Plan);
        Assert.True(await claim.CompleteAsync(Token));
    }

    [Fact]
    public async Task CachedAndOfflineDagAccess_RequireAnActiveStoreAtItsOriginalLocation()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var backup = Backup(await RestoreCopyAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            backup.VerifyAsync(target.Incarnation, target.Run, target.Version, target.Digest, Token));
        await ChangeAsync(target, $"update {Schema}.orcacore_activation set seal=0x00");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(target.Run), Token));
        // The cross-aggregate fixture starts with an unfenced DAG creation on a fresh ID.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DagRunCertification.CrossAggregateIdentityAsync(store, store, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AcquireDagRunLeaseAsync(new(target.Run, Guid.NewGuid(), Guid.NewGuid(),
                DagRunLeasePurposeV1.Admission, null, TimeSpan.FromSeconds(5)), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => VerifyAsync(target));
        Assert.Null((await Live.PrepareAsync(Pin(target), backup, true, Token)).Plan);
    }

    [Fact]
    public async Task ObserverCleanup_RejectsDamagedRecipientInsteadOfDroppingTheSubscription()
    {
        await DagRunCertification.FencedAppendAndObserversAsync(store, store, Token);
        var target = await ReadTargetAsync();
        await using var connection = Connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"select subscription_id,recipient_host_id from {Schema}.dag_run_subscriptions";
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        var subscription = reader.GetGuid(0);
        var host = reader.GetGuid(1);
        await reader.DisposeAsync();
        await ChangeAsync(target, $"update {Schema}.orcacore_workflow_records set recipient_id=newid() " +
            "where family='outbox' and instance_id=@id and recipient_id is not null");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.UnsubscribeDagRunAsync(subscription, host, Token));
        command.CommandText = $"select subscription_id from {Schema}.dag_run_subscriptions";
        Assert.Equal(subscription, await command.ExecuteScalarAsync(Token));
    }

#endif
    private DagRunSqlStore Live => DagRunSqlMaintenance.OpenStore(ConnectionString, Schema);
    private static DagSqlTarget Pin(Target target) =>
        new(target.Incarnation, target.Run, target.Version, target.Digest);

    // The test owns an isolated container/schema and has stopped its only host. Restore the full
    // committed image in a separate schema before injecting a fault. Never copy from damaged rows.
    private async Task<string> RestoreCopyAsync()
    {
        var backup = "restore_" + Guid.NewGuid().ToString("N");
        await using var connection = Connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"create schema {backup}";
        await command.ExecuteNonQueryAsync(Token);
        command.CommandText = $"select table_name from information_schema.tables where table_schema='{Schema}'";
        var tables = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(Token))
            while (await reader.ReadAsync(Token))
                tables.Add(reader.GetString(0));
        Assert.NotEmpty(tables);
        foreach (var table in tables)
        {
            Assert.Matches("^[a-z_]+$", table);
#if ORCACORE_POSTGRESQL_DAG_STORE
            command.CommandText = $"create table {backup}.{table} as table {Schema}.{table}";
#else
            command.CommandText = $"select * into {backup}.{table} from {Schema}.{table}";
#endif
            await command.ExecuteNonQueryAsync(Token);
#if !ORCACORE_POSTGRESQL_DAG_STORE
            // SELECT INTO copies surviving identities. A rolled-back or deleted item can still
            // have consumed the last allocation, including the duplicate start in this fixture.
            if (table is not ("dag_runs" or "dag_run_lease_requests" or "orcacore_workflow_records")) continue;
            command.CommandText = $"select convert(bigint,last_value) from sys.identity_columns " +
                                  $"where object_id=object_id('{Schema}.{table}')";
            if (await command.ExecuteScalarAsync(Token) is long last)
            {
                command.CommandText = FormattableString.Invariant(
                    $"dbcc checkident ('{backup}.{table}', reseed, {last}) with no_infomsgs");
                await command.ExecuteNonQueryAsync(Token);
            }
#endif
        }

#if !ORCACORE_POSTGRESQL_DAG_STORE
        command.CommandText = $"""
            create sequence {backup}.orcacore_worker_turn as bigint start with 1 increment by 1 minvalue 1 no cycle no cache;
            declare @last bigint=(select convert(bigint,last_used_value) from sys.sequences
                                  where object_id=object_id('{Schema}.orcacore_worker_turn'));
            declare @position bigint=0;
            while @position<@last set @position=next value for {backup}.orcacore_worker_turn;
            """;
        await command.ExecuteNonQueryAsync(Token);
#endif
        return backup;
    }

    private DagRunSqlStore Backup(string schema) => DagRunSqlMaintenance.OpenStore(ConnectionString, schema);

    private async Task DamageAsync(Target target)
    {
        await ChangeAsync(target, $"update {Schema}.dag_runs set checkpoint_payload=@bytes where run_id=@id");
        await ChangeAsync(target, $"delete from {Schema}.dag_run_nodes where run_id=@id and ordinal=0");
        Assert.Equal("checkpoint-and-nodes", (await VerifyAsync(target)).Reason);
    }

    [Fact]
    public async Task Repair_AbortsAtomicallyAndRecognizesLostCommitReplies()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var pin = Pin(target);
        var baseline = await VerifyAsync(target);
        var backupSchema = await RestoreCopyAsync();
        var backup = Backup(backupSchema);
        await DamageAsync(target);
        var damaged = await VerifyAsync(target);

        Assert.Null((await Live.PrepareAsync(pin, backup, false, Token)).Plan);
        Assert.Null((await Live.PrepareAsync(pin, Live, true, Token)).Plan);
        var checkedPlan = await Live.PrepareAsync(pin, backup, true, Token);
        Assert.Equal("checkpoint-and-nodes", checkedPlan.Reason);
        var plan = Assert.IsType<string>(checkedPlan.Plan);
        Assert.Equal(128, plan.Length);
        Assert.Null((await Live.RepairAsync(pin, backup, false, plan, Token)).Plan);
        Assert.Null((await Live.RepairAsync(pin, backup, true, damaged.Plan!, Token)).Plan);
        Assert.Null((await Live.RepairAsync(pin, backup, true, new string('0', 128), Token)).Plan);

        foreach (var cut in new[] { DagRepairCut.BeforeWrite, DagRepairCut.AfterPayload, DagRepairCut.BeforeCommit })
        {
            var result = await Live.RepairAsync(pin, backup, true, plan, Token, cut);
            Assert.Equal("maintenance-aborted", result.Reason);
            Assert.Equal(damaged, await VerifyAsync(target));
            Assert.Equal(checkedPlan, await Live.PrepareAsync(pin, backup, true, Token));
        }

        var unknown = await Live.RepairAsync(pin, backup, true, plan, Token, DagRepairCut.AfterCommit);
        Assert.Equal("commit-unknown", unknown.Reason);
        Assert.Equal(baseline, await VerifyAsync(target));
        Assert.Equal("unchanged", (await Live.RepairAsync(pin, backup, true, plan, Token)).Reason);
        Assert.Null((await Live.RepairAsync(pin, backup, true, new string('0', 128), Token)).Plan);
        Assert.Equal(baseline, await VerifyAsync(target));
    }

    [Fact]
    public async Task Repair_RejectsProjectionDriftLiveTurnsAndMissingHistory()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var pin = Pin(target);
        var backup = Backup(await RestoreCopyAsync());
        await ChangeAsync(target, $"delete from {Schema}.dag_run_nodes where run_id=@id and ordinal=0");
        var original = await Live.PrepareAsync(pin, backup, true, Token);
        Assert.Equal("nodes", original.Reason);
        await ChangeAsync(target, $"delete from {Schema}.dag_run_nodes where run_id=@id and ordinal=1");
        Assert.Equal("stale-plan", (await Live.RepairAsync(pin, backup, true, original.Plan!, Token)).Reason);
        var plan = (await Live.PrepareAsync(pin, backup, true, Token)).Plan!;
        var turn = await store.AcquireDagRunLeaseAsync(new(target.Run, Guid.NewGuid(), Guid.NewGuid(),
            DagRunLeasePurposeV1.Admission, null, TimeSpan.FromSeconds(5)), Token);
        Assert.Equal("live-turn", (await Live.RepairAsync(pin, backup, true, plan, Token)).Reason);
        await store.ReleaseDagRunLeaseAsync(turn.Fence!, Token);
        Assert.Equal("operational-evidence", (await Live.RepairAsync(pin, backup, true, plan, Token)).Reason);

        await ChangeAsync(target, $"delete from {Schema}.dag_run_events where run_id=@id and stream_version=1");
        Assert.Equal("incomplete-history", (await Live.RepairAsync(pin, backup, true, plan, Token)).Reason);
        Assert.Equal("incomplete-history", (await VerifyAsync(target)).Reason);
    }

    [Theory]
    [InlineData("dag_run_nodes")]
    [InlineData("dag_runs")]
    public async Task Repair_RefusesAPopulatedExtraColumnIntroducedAfterPlanning(string table)
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var before = await VerifyAsync(target);
        var plan = await Live.PrepareAsync(Pin(target), backup, true, Token);
        Assert.NotNull(plan.Plan);

        await using var connection = Connect();
        await connection.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"alter table {Schema}.{table} add external_note int null";
        await command.ExecuteNonQueryAsync(Token);
        await ChangeAsync(target, $"update {Schema}.{table} set external_note=73 where run_id=@id");

        var result = await Live.RepairAsync(Pin(target), backup, true, plan.Plan, Token);
        Assert.Equal("maintenance-aborted", result.Reason);
        var fresh = await Live.PrepareAsync(Pin(target), backup, true, Token);
        Assert.Equal("maintenance-aborted", fresh.Reason);
        Assert.Null(fresh.Plan);
        Assert.Equal(before, await VerifyAsync(target));
        command.CommandText = $"select external_note from {Schema}.{table} where external_note is not null";
        Assert.Equal(73, await command.ExecuteScalarAsync(Token));
    }

    [Fact]
    public async Task Repair_RefusesAnExternalCascadeOutsideTheWriteAllowlist()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var before = await VerifyAsync(target);
        var plan = await Live.PrepareAsync(Pin(target), backup, true, Token);
        Assert.NotNull(plan.Plan);
#if ORCACORE_POSTGRESQL_DAG_STORE
        const string keyType = "uuid";
#else
        const string keyType = "uniqueidentifier";
#endif
        await ChangeAsync(target,
            $"create table {Schema}.external_notes(run_id {keyType},ordinal int,foreign key(run_id,ordinal) " +
            $"references {Schema}.dag_run_nodes(run_id,ordinal) on delete cascade);" +
            $"insert into {Schema}.external_notes values (@id,1)");
        var result = await Live.RepairAsync(Pin(target), backup, true, plan.Plan, Token);
        Assert.Equal("maintenance-aborted", result.Reason);
        Assert.Equal(before, await VerifyAsync(target));
        await ChangeAsync(target, $"update {Schema}.external_notes set ordinal=1 where run_id=@id");
    }

    [Fact]
    public async Task Repair_RespectsTheProviderLockDeadlineAndRetainsTheOldProjection()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var pin = Pin(target);
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var before = await Live.PrepareAsync(pin, backup, true, Token);
        Assert.NotNull(before.Plan);
        await using var blocker = Connect();
        await blocker.OpenAsync(Token);
        await using var transaction = await blocker.BeginTransactionAsync(Token);
        await using var command = blocker.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"update {Schema}.dag_run_nodes set node_id=node_id";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
        var abort = await Live.RepairAsync(pin, backup, true, before.Plan, Token);
        Assert.Equal("maintenance-aborted", abort.Reason);
        await transaction.RollbackAsync(Token);
        Assert.Equal(before, await Live.PrepareAsync(pin, backup, true, Token));
    }

    [Fact]
    public async Task Repair_RefusesAnObserverChangeAndAChangedBackupEvenWhenTheDigestMatches()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        var pin = Pin(target);
        var backupSchema = await RestoreCopyAsync();
        var backup = Backup(backupSchema);
        await ChangeAsync(target, $"delete from {Schema}.dag_run_nodes where run_id=@id and ordinal=0");
        var before = await Live.PrepareAsync(pin, backup, true, Token);
        Assert.NotNull(before.Plan);
        var cursor = new DagRunSubscriptionV1(Guid.NewGuid(), Guid.NewGuid(), target.Run,
            new StreamVersion(target.Version), TimeSpan.FromSeconds(30));
        await store.SubscribeDagRunAsync(cursor, Token);
        Assert.Equal("operational-evidence", (await Live.RepairAsync(pin, backup, true, before.Plan, Token)).Reason);
        await ChangeAsync(target, $"delete from {backupSchema}.dag_run_nodes where run_id=@id and ordinal=0");
        Assert.Equal("unverified-backup", (await Live.RepairAsync(pin, backup, true, before.Plan, Token)).Reason);
        Assert.Equal("nodes", (await VerifyAsync(target)).Reason);
    }

    [Fact]
    public async Task Repair_RefusesAChildKeyHeldByAnotherRunEvenIfTheBackupAgrees()
    {
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var target = await ReadTargetAsync();
        await DagRunCertification.CreationAndReplayAsync(store, Token);
        var child = DagRunStateReducer.ChildId(target.Run, 0);
        await ChangeAsync(target,
            $"update {Schema}.dag_run_nodes set child_id='{child:D}' where run_id<>@id and ordinal=0");
        var backup = Backup(await RestoreCopyAsync());
        await DamageAsync(target);
        var damaged = await VerifyAsync(target);
        var rejected = await Live.PrepareAsync(Pin(target), backup, true, Token);
        Assert.Equal("inconsistent-duties", rejected.Reason);
        Assert.Null(rejected.Plan);
        Assert.Equal(damaged, await VerifyAsync(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Repair_ResumesPendingDutiesAcrossColdHosts(bool cancel)
    {
        IServiceCollection Services() =>
#if ORCACORE_POSTGRESQL_DAG_STORE
            new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(new(ConnectionString, Schema));
#else
            new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(ConnectionString, Schema));
#endif
        return DagRunCertification.RepairAndResumeAsync(Services, cancel, async stage =>
        {
            var target = await ReadTargetAsync();
            var pin = Pin(target);
            var baseline = await VerifyAsync(target);
            Assert.Equal(DagVerificationStatus.Verified, baseline.Status);
            var backupSchema = await RestoreCopyAsync();
            var backup = Backup(backupSchema);
            if (stage is "pending-start" or "pending-join")
            {
                var altered = await RestoreCopyAsync();
                var kind = stage == "pending-start" ? "dag-child-start-v1" : "dag-child-join-v1";
#if ORCACORE_POSTGRESQL_DAG_STORE
                await ChangeAsync(target,
                    $"delete from {altered}.orcacore_outbox where dag_run_owner=@id and kind='{kind}'");
#else
                await ChangeAsync(target, $"delete from {altered}.orcacore_workflow_records " +
                    $"where family='outbox' and lane='{kind}'");
#endif
                Assert.Equal("operational-evidence", (await Live.PrepareAsync(pin, Backup(altered), true, Token)).Reason);
            }

#if !ORCACORE_POSTGRESQL_DAG_STORE
            if (stage == "waiting")
            {
                // A matching copy of altered child history must not overrule reducer lineage.
                const string firstFact = "where stream_version=1 and event_type='WorkflowStartedEvent'";
                await ChangeAsync(target, $"update {Schema}.orcacore_stream_events " +
                    $"set payload=replace(payload,convert(nvarchar(36),@id),convert(nvarchar(36),newid())) {firstFact}");
                var altered = Backup(await RestoreCopyAsync());
                Assert.Equal("inconsistent-duties", (await Live.PrepareAsync(pin, altered, true, Token)).Reason);
                await ChangeAsync(target, $"update {Schema}.orcacore_stream_events " +
                    $"set payload=(select payload from {backupSchema}.orcacore_stream_events {firstFact}) {firstFact}");
            }
#endif
            await DamageAsync(target);
            var comparison = await Live.PrepareAsync(pin, backup, true, Token);
            Assert.True(comparison.Plan is not null, $"{stage} rejected: {comparison.Reason}");
            if (stage == "pending-start")
            {
                await InvokeMaintenanceAsync(target, backupSchema, comparison.Plan, false);
                await InvokeMaintenanceAsync(target, backupSchema, comparison.Plan, true);
            }
            else
            {
                var result = await Live.RepairAsync(pin, backup, true, comparison.Plan, Token);
                Assert.Equal("repaired", result.Reason);
            }

            Assert.Equal(baseline, await VerifyAsync(target));
            Assert.Equal("unchanged", (await Live.RepairAsync(pin, backup, true, comparison.Plan, Token)).Reason);
        }, Token, WaitForSettledClaimsAsync);
    }

    // Seeing a terminal fact can precede the worker's acknowledgement. Quiesce the real hosts
    // before taking a protected copy, retaining intentional pending duties on the earlier stops.
    private async Task WaitForSettledClaimsAsync(bool terminal, CancellationToken token)
    {
        // The storage worker runs in real time. Bound the wait even without a test cancellation deadline.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        token = deadline.Token;
        await using var connection = Connect();
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
#if ORCACORE_POSTGRESQL_DAG_STORE
        command.CommandText = $"select 1 from {Schema}.orcacore_outbox where state='Claimed'" +
            (terminal ? " or (dag_run_owner is not null and recipient_host_id is null and state in ('Pending','Retryable'))" : "");
#else
        command.CommandText = $"select 1 from {Schema}.orcacore_workflow_records where family='outbox' " +
            $"and (state={(int)OutboxRecordState.Claimed}" +
            (terminal ? $" or (recipient_id is null and state in ({(int)OutboxRecordState.Pending},{(int)OutboxRecordState.Retryable}) " +
                "and lane in ('dag-child-start-v1','dag-child-join-v1','dag-child-cancel-v1','dag-run-ready-v1'))" : "") + ")";
#endif
        while (await command.ExecuteScalarAsync(token) is not null)
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
    }

    private async Task InvokeMaintenanceAsync(Target target, string backupSchema, string plan, bool apply)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList =
            {
                typeof(DagRunSqlMaintenance).Assembly.Location, apply ? "--apply" : "--dry-run", Schema,
                target.Incarnation.ToString("D"), target.Run.ToString("D"),
                target.Version.ToString(CultureInfo.InvariantCulture), target.Digest,
                "--protected-backup", backupSchema, "--quiesced", "--projection-only"
            }
        };
        if (apply)
        {
            start.ArgumentList.Add("--plan");
            start.ArgumentList.Add(plan);
        }
        start.Environment["ORCACORE_DAG_CONNECTION_STRING"] = ConnectionString;
        start.Environment["ORCACORE_DAG_BACKUP_CONNECTION_STRING"] = ConnectionString;
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token);
        Assert.Equal(apply ? 0 : 1, process.ExitCode);
        Assert.EndsWith("plan=" + plan, output.Trim());
    }
}
