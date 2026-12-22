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
using OrcaCore.Providers.SqlServer.Internal;
#endif

#if ORCACORE_POSTGRESQL_DAG_STORE
namespace OrcaCore.Providers.PostgreSql.Tests;
#else
namespace OrcaCore.Providers.SqlServer.Tests;
#endif

public sealed partial class DagRunSqlVerificationTests
{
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
        }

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
#if ORCACORE_POSTGRESQL_DAG_STORE
                var kind = stage == "pending-start" ? "dag-child-start-v1" : "dag-child-join-v1";
                await ChangeAsync(target,
                    $"delete from {altered}.orcacore_outbox where dag_run_owner=@id and kind='{kind}'");
#else
                await ChangeAsync(target, $"update {altered}.orcacore_provider_state set " +
                    "payload_json=json_modify(payload_json,'strict $.outbox',json_query('[]')) where state_key=N'workflow'");
#endif
                Assert.Equal("operational-evidence", (await Live.PrepareAsync(pin, Backup(altered), true, Token)).Reason);
            }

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
        while (await command.ExecuteScalarAsync(token) is not null)
#else
        command.CommandText = $"select payload_json from {Schema}.orcacore_provider_state where state_key=N'workflow'";
        while (await command.ExecuteScalarAsync(token) is string json &&
               SqlServerWorkflowStore.ReadSnapshot(json).Outbox.Any(row => row.State == OutboxRecordState.Claimed ||
                   terminal && row.Write.DagRunOwner is not null && row.Write.RecipientHostId is null &&
                   row.State is OutboxRecordState.Pending or OutboxRecordState.Retryable))
#endif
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
