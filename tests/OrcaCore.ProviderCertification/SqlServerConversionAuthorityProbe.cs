using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    public static async Task PurgeProtectedAsync(Func<IServiceCollection> services, Type providerType,
        Func<bool, CancellationToken, Task> inspect)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = new Fixture(services, ct, Case.TerminationRetiresReadyAdmission);
        await f.InitializeAsync(providerType);
        var actor = f.Actor();
        await PrepareRequiredAdmissionAsync(f, actor);
        Assert.Equal(DurableCommandOutcome.Committed, (await actor.Processor.ProcessAsync(new TerminateWorkflowCommand
            { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, ct)).Outcome);
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        var confirmation = StopConfirmationId.Create("purge-" + f.Partition.Value);
        var recovery = f.Host.GetRequiredService<IDurableResourceLeaseRecovery>();
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, ct));
        var outbox = f.Host.GetRequiredService<IWorkflowOutboxStore>();
        foreach (var work in await outbox.ClaimAsync(new OutboxClaimRequest(128, f.Clock.Now.AddMinutes(1), TimeSpan.FromMinutes(1)), ct))
            Assert.True(await outbox.MarkAsync(work.OutboxRecordId, work.DispatchAttempt, OutboxRecordState.Dispatched, ct));
        var maintenance = f.Host.GetRequiredService<IWorkflowProviderMaintenanceStore>();
        var purged = await maintenance.PurgeForMaintenanceAsync(new(f.Owner, f.Clock.Now), ct);
        Assert.True(purged.Disposition == WorkflowProviderMaintenanceDisposition.Purged, purged.ToString());
        await inspect(false, ct);
        await f.Pools.PurgeReleaseEvidenceAsync(f.Owner, ct);
        Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, ct)).HasValue);
        await inspect(true, ct);
    }
}

public static class SqlServerConversionAuthorityProbe
{
    public static string Empty(Guid store, Guid id) =>
        JsonSerializer.Serialize(new InstanceAuthority { Store = store, Instance = id },
            InstanceAuthorityJson.Default.InstanceAuthority);

    public static ProviderCommitBatch ProtectedBatch()
    {
        var batch = ProviderNativeFaultCertification.WorkflowBatch();
        var checkpoint = batch.Checkpoint!;
        var position = new DurableExecutionEnvelopeV2
        {
            InstanceId = batch.StreamId.InstanceId, EnvelopeVersion = 2, ContinueAsNewGeneration = 0,
            RootFiberId = "root", StatePayload = checkpoint.Payload, StateContentType = checkpoint.ContentType,
            PlanBinding = new()
            {
                DefinitionId = checkpoint.DefinitionId!, DefinitionVersion = checkpoint.DefinitionVersion!,
                CompilerFormatVersion = 1, CompilerProfileId = "v1", PlanFingerprint = "plan",
                ProtectedPolicyDigest = "protected"
            },
            Fibers = [new()
            {
                FiberId = "root", InstructionId = "body", Phase = DurableFiberPhase.Runnable,
                LoopIteration = 0, NextScopeEntrySequence = 1, LogicalOperationKey = "op", RetryAttempt = 1,
                AttemptInFlight = true
            }],
            Scopes = [], Scheduler = new() { RunnableFiberIds = ["root"] }
        };
        var saved = checkpoint with { ContentType = DurableExecutionEnvelopeV2.ContentType, Payload = position.Serialize() };
        return batch with
        {
            Checkpoint = saved, OwnerProtectedHead = ProtectedPosition.From(saved),
            OwnerCurrentAttempts = new Dictionary<string, AttemptPosition> { ["op"] = new(0, 1, null) { DispatchAdmitted = false } }
        };
    }

    public static async Task<Func<IWorkflowEventStore, Task>> PrepareAsync(IWorkflowEventStore old,
        ProviderCommitBatch batch, DateTimeOffset time, bool returned, CancellationToken token)
    {
        var id = batch.StreamId.InstanceId.Value;
        var source = Assert.IsAssignableFrom<IInstanceAuthorityStore>(old);
        var scheduler = Assert.IsAssignableFrom<IFencedTimerScheduler>(old);
        scheduler.InstanceAuthorityClock.TestUtcNow = () => time;
        Assert.True((await old.AppendAsync(batch, token)).IsSuccess);
        var dispatch = await source.UpdateAuthorityAsync(id, (row, now) =>
        {
            var grant = row.Take(Guid.NewGuid(), "partition", now, InstanceControl.None)!;
            var call = new PhysicalDispatch(Guid.NewGuid(), grant, 0, "op", 1, true);
            Assert.True(row.Admit(call, now));
            if (returned) Assert.True(row.RecordReturn(call, now));
            return call;
        }, token);
        var duration = TimeSpan.FromMinutes(5);
        var timer = Assert.Single(await scheduler.ClaimTimersAsync(1, duration, token));
        var work = Assert.Single(await Assert.IsAssignableFrom<IWorkflowOutboxStore>(old)
            .ClaimAsync(new OutboxClaimRequest(1, time, duration), token));
        Assert.Equal(0, work.Generation);
        if (work.Kind == OutboxKinds.WorkflowEvent)
            Assert.True(await Assert.IsAssignableFrom<IExternalDispatchGuard>(old).BeginSendAsync(work, null, token));
        return async reopened =>
        {
            var timers = Assert.IsAssignableFrom<IFencedTimerScheduler>(reopened);
            var outbox = Assert.IsAssignableFrom<IWorkflowOutboxStore>(reopened);
            var owner = Assert.IsAssignableFrom<IInstanceAuthorityStore>(reopened);
            var rollback = time.AddSeconds(-1);
            timers.InstanceAuthorityClock.TestUtcNow = () => rollback;
            async Task RejectOldAsync()
            {
                Assert.False(await timers.SettleTimerAsync(timer, true, token));
                Assert.False(await timers.SettleTimerAsync(timer, false, token));
                Assert.False(await outbox.MarkAsync(work.OutboxRecordId, work.DispatchAttempt, OutboxRecordState.Dispatched, token));
                Assert.False(await outbox.MarkPoisonedAsync(work.OutboxRecordId, work.DispatchAttempt, "stale", null, token));
                Assert.False(await outbox.ReleaseAsync(work.OutboxRecordId, work.DispatchAttempt, token));
                if (work.Kind == OutboxKinds.WorkflowEvent)
                    Assert.False(await Assert.IsAssignableFrom<IExternalDispatchGuard>(reopened).BeginSendAsync(work, null, token));
                await owner.UpdateAuthorityAsync(id, (row, now) =>
                {
                    Assert.True(row.Floor >= time);
                    Assert.False(row.RecordReturn(dispatch, now));
                    Assert.False(row.ObserveActivity(dispatch, now));
                    Assert.Null(row.Renew(dispatch.Grant, now));
                    Assert.False(row.Release(dispatch.Grant, now, false));
                    Assert.False(row.Allows(batch with { Owner = dispatch.Grant }, now));
                    Assert.Equal(dispatch, row.Activity[dispatch.Id].Dispatch);
                    Assert.True(row.CanAdmitProtectedAttempt("op", 0, 2));
                    return true;
                }, token);
            }
            await RejectOldAsync();
            var next = Assert.Single(await timers.ClaimTimersAsync(1, duration, token));
            Assert.NotEqual(timer.Attempt, next.Attempt);
            var retry = Assert.Single(await outbox.ClaimAsync(1, token));
            Assert.Equal(work.OutboxRecordId, retry.OutboxRecordId);
            Assert.Equal(work.DispatchAttempt + 1, retry.DispatchAttempt);
            await owner.UpdateAuthorityAsync(id, (row, now) =>
            {
                Assert.Null(row.Current);
                Assert.True(row.Epoch > dispatch.Grant.Epoch);
                Assert.NotNull(row.NextRecoveryAt);
                Assert.True(row.NextRecoveryAt <= row.Floor);
                var grant = row.Take(Guid.NewGuid(), "partition", now, InstanceControl.None)!;
                Assert.NotEqual(dispatch.Grant.Store, grant.Store);
                return true;
            }, token);
            await RejectOldAsync();
            Assert.True(await timers.SettleTimerAsync(next, true, token));
            if (work.Kind == OutboxKinds.WorkflowEvent)
                Assert.True(await Assert.IsAssignableFrom<IExternalDispatchGuard>(reopened).BeginSendAsync(retry, null, token));
            Assert.True(await outbox.MarkAsync(retry.OutboxRecordId, retry.DispatchAttempt, OutboxRecordState.Dispatched, token));
        };
    }

    // Bind the damaged observation set to the real returned dispatch and reseal
    // its checkpoint. A byte-integrity comparison alone would accept this.
    public static Task<CheckpointWrite> WithConflictingEvidenceAsync(IWorkflowEventStore store, CheckpointWrite checkpoint,
        string defect, CancellationToken token) =>
        Assert.IsAssignableFrom<IInstanceAuthorityStore>(store).UpdateAuthorityAsync(checkpoint.InstanceId.Value, (row, _) =>
        {
            var coordinate = row.Attempts!["op"];
            var dispatch = coordinate.LastProtectedDispatch! with { EvidenceCorrelation = Guid.NewGuid() };
            row.Attempts["op"] = coordinate with { LastProtectedDispatch = dispatch };
            row.Activity[dispatch.Id] = row.Activity[dispatch.Id] with { Dispatch = dispatch };
            var grant = dispatch.Grant;
            var proof = new DurableProtectedDispatch(grant.Store, grant.Boot, grant.Epoch, grant.Revision, grant.ControlRevision,
                dispatch.Id, dispatch.EvidenceCorrelation!.Value, dispatch.Operation, dispatch.Attempt, null, new string('a', 64));
            var receipt = new DurableProtectedObservation(proof, "issuer", 1, "policy", "Accepted", "id", "reference",
                "remote", ValidationPath: "verify");
            var rejected = receipt with { Verdict = "Rejected", ValidationPath = null };
            var history = defect switch
            {
                "conflict" => new DurableProtectedEffectHistory([rejected, rejected with { Reference = "other" }], []),
                "missing" => new DurableProtectedEffectHistory([receipt], []),
                _ => new DurableProtectedEffectHistory([receipt], [receipt])
            };
            var position = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload) with
            {
                OwnedObligations = [new()
                {
                    Kind = DurableOwnedObligationKind.Resource, ObligationId = "lease", FiberId = "root",
                    RegistrationSequence = 1, ProtectedEffects = history
                }]
            };
            var altered = checkpoint with { Payload = position.Serialize() };
            row.ProtectedHead = ProtectedPosition.From(altered);
            return altered;
        }, token).AsTask();
}
