using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    public static async Task DetachBeforeEntryAsync<TCut>(IServiceProvider host, InstanceId instance,
        CancellationToken token) where TCut : Exception
    {
        await Assert.ThrowsAsync<TCut>(() => host.GetRequiredService<DurableWorkflowRuntime>().DriveAsync(instance, token));
        var processor = host.GetRequiredService<DurableCommandProcessor>();
        Assert.Equal(DurableCommandOutcome.Committed, (await processor.ProcessAsync(new TerminateWorkflowCommand
            { CommandId = CommandId.New(), InstanceId = instance, RequestedAt = DateTimeOffset.UtcNow }, token)).Outcome);
    }

    public enum DispositionCut { FirstWins, SecondWins, RejectLive, RejectOldGrant, SubstitutedCheckpoint, SubstitutedClose,
        DeadlineBeforeTombstone, WorkerCapability }

    // Stop after governance acceptance, before the caller writes the workflow tombstone.
    // No callback, StartOrGet or competing caller may be required to rediscover that duty.
    public static async Task VerifyDispositionAsync(Func<IServiceCollection> services, Type? providerType,
        DispositionCut cut)
    {
        if (cut == DispositionCut.DeadlineBeforeTombstone)
        {
            await RunLiveConfirmationAsync(services, providerType, withDeadline: true);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var f = new Fixture(services, deadline.Token, Case.TerminationRetiresReadyAdmission);
        await f.InitializeAsync(providerType);
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(f.EventStore);
        if (cut == DispositionCut.WorkerCapability)
        {
            await VerifyRecoverySelectionAsync(f, authority);
            return;
        }
        var id = StopConfirmationId.Create("stop-" + f.Partition.Value);
        var actor = f.Actor();
        await PrepareRequiredAdmissionAsync(f, actor);
        if (cut == DispositionCut.SubstitutedClose)
        {
            await RejectSubstitutedCloseAsync(f, actor, authority);
            return;
        }
        if (cut is DispositionCut.RejectLive or DispositionCut.RejectOldGrant or DispositionCut.SubstitutedCheckpoint)
        {
            var version = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
            var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
            if (cut == DispositionCut.SubstitutedCheckpoint)
            {
                // A partial restore changes only the workflow payload at the
                // same stream position. The independent authority copy survives.
                var checkpoint = await f.CheckpointAsync();
                var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
                var forged = envelope with
                {
                    OwnedObligations = envelope.OwnedObligations.Select(lease => lease.ProtectionToken == token.Value
                        ? lease with { LeasePhase = "Quarantined", LeaseQuarantinedAt = f.Clock.Now } : lease).ToArray()
                };
                var pinned = ProtectedPosition.From(checkpoint);
                Assert.Equal(pinned, await authority.UpdateAuthorityAsync(f.Owner.Value, (row, _) => row.ProtectedHead, f.Ct));
                Assert.True((await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, new ProviderCommitBatch
                {
                    StreamId = new(f.Owner), ExpectedVersion = checkpoint.StreamVersion, OwnerProtectedHead = pinned,
                    Checkpoint = checkpoint with { Payload = forged.Serialize() }
                }, f.Ct)).IsSuccess);
                var corrupt = await f.CheckpointAsync();
                Assert.Equal(checkpoint.StreamVersion, corrupt.StreamVersion);
                Assert.Equal("Quarantined", ConfirmationLease(corrupt, token).LeasePhase);
                Assert.Equal(ResourcePoolStopConfirmationStatus.TokenNotFound,
                    await f.Pools.ConfirmAndReleaseAsync(new(f.Owner, f.Lease.HolderKey!, token, id, f.Clock.Now), f.Ct));

                // A damaged discovery row must not abort the sweep before
                // healthy workflows and the operator gauges are visited.
                foreach (var payload in new[]
                         {
                             "{"u8.ToArray(),
                             (envelope with { OwnedObligations = [null!] }).Serialize(),
                             (envelope with { Fibers = [null!] }).Serialize()
                         })
                {
                    Assert.True((await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, new ProviderCommitBatch
                    {
                        StreamId = new(f.Owner), ExpectedVersion = checkpoint.StreamVersion, OwnerProtectedHead = pinned,
                        Checkpoint = checkpoint with { Payload = payload }
                    }, f.Ct)).IsSuccess);
                    Assert.Equal(payload, (await f.CheckpointAsync()).Payload);
                    await DurableScopedReservationRecovery.SweepAsync(f.EventStore, f.ProjectionStore, f.Pools,
                        actor.Processor, f.Clock.TimeProvider, f.Ct);
                }

                // A forged release is also a cleanup candidate. A maintenance
                // worker must not free capacity using only the stream version.
                var released = envelope with
                {
                    OwnedObligations = envelope.OwnedObligations.Select(lease => lease.ProtectionToken == token.Value
                        ? lease with { LeasePhase = "Released" } : lease).ToArray()
                };
                Assert.True((await InstanceOwnerTests.AppendFixtureAsync(f.EventStore, new ProviderCommitBatch
                {
                    StreamId = new(f.Owner), ExpectedVersion = checkpoint.StreamVersion, OwnerProtectedHead = pinned,
                    Checkpoint = checkpoint with { Payload = released.Serialize() }
                }, f.Ct)).IsSuccess);
                await DurableScopedReservationRecovery.SweepAsync(f.EventStore, f.ProjectionStore, f.Pools,
                    actor.Processor, f.Clock.TimeProvider, f.Ct);
                Assert.NotNull(await authority.UpdateAuthorityAsync(f.Owner.Value, (row, _) => row.EvidenceCheckAt, f.Ct));
            }
            else if (cut == DispositionCut.RejectLive)
            {
                // Deliberately bypass the host precheck. The provider must not accept a stale
                // caller's request merely because the exposed holder and token match.
                Assert.Equal(ResourcePoolStopConfirmationStatus.TokenNotFound,
                    await f.Pools.ConfirmAndReleaseAsync(new(f.Owner, f.Lease.HolderKey!, token, id, f.Clock.Now), f.Ct));
            }
            else
            {
                var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(f.Owner.Value,
                    (row, now) => row.Take(Guid.NewGuid(), f.Partition.Value, now, InstanceControl.None), f.Ct));
                var renewed = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(f.Owner.Value,
                    (row, now) => row.Renew(grant, now), f.Ct));
                var previous = GovernanceFence.Owner.Value;
                GovernanceFence.Owner.Value = grant;
                try
                {
                    var error = await Record.ExceptionAsync(() =>
                        f.Pools.ReleaseAsync(new(f.Owner, f.Lease.HolderKey!, f.Clock.Now), f.Ct));
                    Assert.True(error is InvalidOperationException or WorkflowConcurrencyException,
                        $"A stale grant revision released a live protected group or failed unexpectedly: {error}");
                }
                finally
                {
                    GovernanceFence.Owner.Value = previous;
                    Assert.True(await authority.UpdateAuthorityAsync(f.Owner.Value,
                        (row, now) => row.Release(renewed, now, false), f.Ct));
                }
            }
            Assert.Equal(version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.False((await f.Pools.GetConfirmationBindingAsync(id, f.Ct)).HasValue);
            Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
            Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
            return;
        }

        var first = await DetachAsync(actor);
        var management = f.Host.GetRequiredService<IDurableResourcePoolManagement>();
        foreach (var ticket in first.Original)
            await management.ResizeAsync(ResourcePoolName.Create(ticket.PoolName), 2 * ticket.Count,
                ResourcePoolOperationId.Create("double-" + ticket.PoolName), f.Ct);
        var secondActor = f.Actor();
        await PrepareRequiredAdmissionAsync(f, secondActor, "-second");
        var second = await DetachAsync(secondActor);
        await QueueRivalAsync(f);
        var (winner, loser) = cut == DispositionCut.FirstWins ? (first, second) : (second, first);
        var winnerToken = winner.Request.ProtectionToken;
        var losingToken = loser.Request.ProtectionToken;
        var cold = f.Root();
        var replacement = cold.GetRequiredService<IResourcePoolStore>();
        Assert.DoesNotContain(winner.Request.HolderInstanceId.Value, await authority.DiscoverExpiredAsync(100, f.Ct));
        Assert.Equal(ResourcePoolStopConfirmationStatus.Released,
            await f.Pools.ConfirmAndReleaseAsync(winner.Request, f.Ct));
        var accepted = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        Assert.Equal(ResourcePoolStopConfirmationStatus.ConfirmationConflict,
            await replacement.ConfirmAndReleaseAsync(loser.Request, f.Ct));
        Assert.Equal(ResourcePoolStopConfirmationStatus.AlreadyConfirmed,
            await replacement.ConfirmAndReleaseAsync(winner.Request, f.Ct));
        Assert.Equal(accepted, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(winnerToken, (await replacement.GetConfirmationBindingAsync(id, f.Ct)).Value);
        Assert.False((await replacement.GetReleaseEvidenceAsync(losingToken, f.Ct)).HasValue);
        Assert.Equal(loser.Original, await f.TicketsAsync(loser.Request.HolderInstanceId));
        var receipt = (await replacement.GetReleaseEvidenceAsync(winnerToken, f.Ct)).Value;
        Assert.Equal(id, receipt.ConfirmationId);
        Assert.Equal(winner.Original, receipt.ReleasedTickets.OrderBy(ticket => ticket.PoolName));
        var promoted = await f.TicketsAsync(f.Rival);
        Assert.Equal(2, promoted.Length);
        Assert.Empty(promoted.Select(t => t.TicketId).Intersect(winner.Original.Select(t => t.TicketId)));
        var owner = winner.Request.HolderInstanceId;
        Assert.Equal("Quarantined", ConfirmationLease((await f.EventStore.LoadCheckpointAsync(owner, f.Ct)).Value,
            winnerToken).LeasePhase);
        Assert.Contains(owner.Value, await authority.DiscoverExpiredAsync(100, f.Ct));
        var takeover = f.Actor();
        {
            // Inject a contradictory retained receipt while preserving all ticket
            // coordinates. A matching group alone must never close the tombstone.
            var good = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var overlay = JsonNode.Parse(good.Record!.Payload.Span)!;
            var wrong = overlay["State"]!["ReleaseEvidence"]!.AsArray()
                .Single(e => e!["ProtectionToken"]?.GetValue<string>() == winnerToken.Value)!;
            if (cut == DispositionCut.FirstWins)
                wrong["Disposition"]!["Purpose"] = "Close";
            else
                wrong["Disposition"]!["OriginalStore"] = Guid.NewGuid();
            Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(f.Partition,
                good.Version, [ManagementRecord(good.Version + 1, JsonSerializer.SerializeToUtf8Bytes(overlay))], f.Ct));
            await takeover.Runtime.DriveAsync(owner, DurableDriveMode.RequiredShared, f.Ct);
            Assert.Equal("Quarantined", ConfirmationLease((await f.EventStore.LoadCheckpointAsync(owner, f.Ct)).Value,
                winnerToken).LeasePhase);
            Assert.True(await authority.UpdateAuthorityAsync(owner.Value,
                (row, _) => row.NextRecoveryAt.HasValue, f.Ct));
            Assert.Equal(promoted, await f.TicketsAsync(f.Rival));
            // Restore only the pre-fault authoritative bytes, never infer a release.
            Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(f.Partition,
                good.Version + 1, [ManagementRecord(good.Version + 2, good.Record.Payload.ToArray())], f.Ct));
        }
        await takeover.Runtime.DriveAsync(owner, DurableDriveMode.RequiredShared, f.Ct);
        var repaired = (await f.EventStore.LoadCheckpointAsync(owner, f.Ct)).Value;
        Assert.Equal(WorkflowInstanceStatus.Terminated, repaired.Status);
        Assert.Equal("Released", ConfirmationLease(repaired, winnerToken).LeasePhase);
        Assert.Equal(id.Value, ConfirmationLease(repaired, winnerToken).AcceptedConfirmationId);
        Assert.DoesNotContain(owner.Value, await authority.DiscoverExpiredAsync(100, f.Ct));
        if (cut == DispositionCut.SecondWins)
            await VerifyPredecessorWakeAsync(f, repaired, winnerToken);
        Assert.Equal(promoted, await f.TicketsAsync(f.Rival));
        var fresh = StopConfirmationId.Create("fresh-" + f.Partition.Value);
        var recovery = cold.GetRequiredService<IDurableResourceLeaseRecovery>();
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await recovery.ConfirmProtectedWorkStoppedAsync(losingToken, fresh, f.Ct));
        Assert.Equal(ProtectedWorkStopConfirmationStatus.ConfirmationConflict,
            await recovery.ConfirmProtectedWorkStoppedAsync(losingToken, id, f.Ct));
        Assert.Equal(losingToken, (await replacement.GetConfirmationBindingAsync(fresh, f.Ct)).Value);
        Assert.Equal(0, f.OwnerCalls);

        async Task<(ResourcePoolStopConfirmationRequest Request, ResourcePoolTicket[] Original)> DetachAsync(Actor host)
        {
            Assert.Equal(DurableCommandOutcome.Committed, (await host.Processor.ProcessAsync(
                new TerminateWorkflowCommand { CommandId = CommandId.New(), InstanceId = f.Owner,
                    RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
            var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
            var checkpoint = await f.CheckpointAsync();
            Assert.Equal(WorkflowInstanceStatus.Terminated, checkpoint.Status);
            Assert.Equal("Quarantined", ConfirmationLease(checkpoint, token).LeasePhase);
            return (new(f.Owner, f.Lease.HolderKey!, token, id, f.Clock.Now), f.Original);
        }
    }

    private static async Task VerifyPredecessorWakeAsync(Fixture f, CheckpointWrite checkpoint, LeaseProtectionToken token)
    {
        // A cancelled loop can leave its last predecessor block in the terminal
        // envelope. A later confirmation writes a checkpoint without any new
        // terminal event, so it must not re-create a runnable predecessor.
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var predecessor = ConfirmationLease(checkpoint, token);
        var blocked = envelope with
        {
            Fibers = envelope.Fibers.Select(fiber => fiber.FiberId == envelope.RootFiberId ? fiber with
            {
                Phase = DurableFiberPhase.Blocked,
                Blocked = new DurableFiberBlock { Reason = DurableFiberBlockedReason.Predecessor,
                    ObligationId = predecessor.ObligationId }
            } : fiber).ToArray()
        };
        var aggregate = await new DurableAggregateLoader(f.EventStore).LoadAsync(checkpoint.InstanceId, f.Ct);
        var payload = blocked.Serialize();
        ProviderCommitBatch Materialize(WorkflowInstanceStatus status) => new DurableCommitMaterializer().CreateBatch(
            checkpoint.InstanceId, checkpoint.StreamVersion, new DurableDecision([], checkpoint with { Payload = payload,
                Status = status }), aggregate, null);
        Assert.True(Materialize(WorkflowInstanceStatus.Waiting).OwnerAwaitingRelease);
        Assert.False(Materialize(WorkflowInstanceStatus.Cancelled).OwnerAwaitingRelease);
        Assert.False(Materialize(WorkflowInstanceStatus.Terminated).OwnerAwaitingRelease);
    }

    private static async Task VerifyRecoverySelectionAsync(Fixture f, IInstanceAuthorityStore authority)
    {
        var recovery = Assert.IsAssignableFrom<IWorkerRecoverySelection>(f.EventStore);
        var id = Guid.CreateVersion7();
        var plan = WorkerCapabilities.ExecutionKey(id, 1, "plan", "manifest", "policy");
        var store = await authority.UpdateAuthorityAsync(id, (row, now) =>
        {
            row.Partition = f.Partition.Value;
            row.Activation = new WorkerActivation(WorkerCapabilities.DefinitionKey(id, 1), plan, ["reader"]);
            row.RecoverAt = now.AddMinutes(-1);
            row.Settlements.Add(Guid.NewGuid(), new(now.AddMinutes(-1), 0, null, row.Store));
            return row.Store;
        }, f.Ct);
        var empty = new HashSet<string>();
        var foreign = new WorkerCapabilities(store, empty, empty, empty, empty)
            { Partition = f.Partition.Value, SettlementOnlyExecutions = new HashSet<string> { plan + " " } };
        var repair = foreign with { SettlementOnlyExecutions = new HashSet<string> { plan } };
        Assert.Empty(await recovery.DiscoverEligibleAsync(foreign, 1, f.Ct));
        Assert.Equal(id, Assert.Single(await recovery.DiscoverEligibleAsync(repair, 1, f.Ct)));
        await authority.UpdateAuthorityAsync(id, (row, _) => row.PendingConfirmations.Add("accepted"), f.Ct);
        Assert.Equal(id, Assert.Single(await recovery.DiscoverEligibleAsync(foreign, 1, f.Ct)));
        Assert.Empty(await recovery.DiscoverEligibleAsync(repair with { Partition = f.Partition.Value + " " }, 1, f.Ct));
    }

    private static async Task RejectSubstitutedCloseAsync(Fixture f, Actor actor, IInstanceAuthorityStore authority)
    {
        // Interrupt W publication after G committed release. Only the saved
        // receipt and elected intent may authorize the next owner to publish.
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        actor.Before = (batch, _) =>
        {
            if (batch.Checkpoint is { } checkpoint && ConfirmationLease(checkpoint, token).LeasePhase == "Released")
                throw new Cut();
            return Task.CompletedTask;
        };
        f.FirstReturn.TrySetResult();
        await Assert.ThrowsAsync<Cut>(() => FinishRequiredAsync(f, actor));
        var saved = await f.CheckpointAsync();
        var pending = ConfirmationLease(saved, token);
        Assert.Equal("Held", pending.LeasePhase);
        Assert.NotNull(pending.Settlement);
        Assert.Single(f.Effects, row => row.Phase == "performed");
        Assert.Empty(await f.TicketsAsync(f.Owner));
        Assert.Empty((await f.HistoryAsync()).OfType<WorkflowResourcePoolReleasedEvent>());
        var good = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var version = good.Version;
        foreach (var defect in new[] { "store", "units", "token", "paired-store" })
        {
            var overlay = JsonNode.Parse(good.Record!.Payload.Span)!;
            var evidence = overlay["State"]!["ReleaseEvidence"]!.AsArray()
                .Single(e => e!["ProtectionToken"]?.GetValue<string>() == token.Value)!;
            Assert.Equal("Close", evidence["Disposition"]!["Purpose"]!.GetValue<string>());
            if (defect == "paired-store")
            {
                var replacement = Guid.NewGuid();
                evidence["Disposition"]!["OriginalStore"] = replacement;
                evidence["OriginalGrant"]!["Store"] = replacement;
            }
            else if (defect == "store") evidence["Disposition"]!["OriginalStore"] = Guid.NewGuid();
            else if (defect == "units") evidence["OriginalGrant"]!["Requirements"]![0]!["Units"] = 999;
            else evidence["OriginalGrant"]!["Tickets"]![0]!["ProtectionToken"] = Guid.NewGuid().ToString("N");
            Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(f.Partition,
                version, [ManagementRecord(version + 1, JsonSerializer.SerializeToUtf8Bytes(overlay))], f.Ct));
            version++;
            var takeover = f.Actor();
            await takeover.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct);
            Assert.Equal(saved.StreamVersion, await f.VersionAsync());
            Assert.Equal(pending.Settlement, ConfirmationLease(await f.CheckpointAsync(), token).Settlement);
            var duty = await authority.UpdateAuthorityAsync(f.Owner.Value,
                (row, _) => row.Settlements[pending.Settlement.IntentId], f.Ct);
            Assert.Equal("unverified-receipt", duty.Reason);
            Assert.Equal(version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            // Different SQL roots have distinct clocks. Preserve the due instant through takeover.
            await authority.UpdateAuthorityAsync(f.Owner.Value, (row, _) => row.Observe(duty.Due), f.Ct);
        }
        Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(f.Partition,
            version, [ManagementRecord(version + 1, good.Record!.Payload.ToArray())], f.Ct));
        await FinishRequiredAsync(f, f.Actor());
        Assert.Equal(version + 1, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(1, f.OwnerCalls);
    }

    public enum StoreCut { OldProtocol, BeforeAcceptance, AfterAcceptance }

    // The isolated test schema has no outside actors. Rotate both authority references and
    // the store marker only after the chosen cut. A previous host remains available solely
    // to inject a late request against that exact token and confirmation ID.
    public static async Task VerifyStoreCutAsync(Func<IServiceCollection> services, Type providerType,
        StoreCut cut, Func<CancellationToken, Task> rotate)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var f = new Fixture(services, deadline.Token, Case.TerminationRetiresReadyAdmission);
        await f.InitializeAsync(providerType);
        var actor = f.Actor();
        await PrepareRequiredAdmissionAsync(f, actor);
        Assert.Equal(DurableCommandOutcome.Committed, (await actor.Processor.ProcessAsync(new TerminateWorkflowCommand
            { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        var id = StopConfirmationId.Create("restore-" + f.Partition.Value);
        var request = new ResourcePoolStopConfirmationRequest(f.Owner, f.Lease.HolderKey!, token, id, f.Clock.Now);
        if (cut == StoreCut.AfterAcceptance)
            Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(request, f.Ct));
        var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var observer = f.Root().GetRequiredService<IDurableResourcePoolManagement>();
        Assert.NotEmpty(await observer.ListAsync(f.Ct));
        await rotate(f.Ct);
        // A host that opened an existing pool without writing is also stale.
        var stale = await Record.ExceptionAsync(() => observer.ResizeAsync(ResourcePoolName.Create("Y"),
            10, ResourcePoolOperationId.Create("stale-observer"), f.Ct).AsTask());
        Assert.True(stale is InvalidDataException or InvalidOperationException,
            $"A read-only pre-restore host was admitted as a new writer: {stale}");
        var management = f.Host.GetRequiredService<IDurableResourcePoolManagement>();
        var rejected = await Record.ExceptionAsync(() => management.ResizeAsync(ResourcePoolName.Create("Y"),
            10, ResourcePoolOperationId.Create("stale-management"), f.Ct).AsTask());
        Assert.True(rejected is InvalidDataException or InvalidOperationException,
            $"A stale host mutated the governance store or failed unexpectedly: {rejected}");
        if (cut == StoreCut.OldProtocol) return;
        var cold = f.Root();
        var pools = cold.GetRequiredService<IResourcePoolStore>();
        Assert.Equal(before.Version, (await cold.GetRequiredService<IDurableResourceGovernanceStore>()
            .LoadLatestAsync(f.Partition, f.Ct)).Version);
        var events = cold.GetRequiredService<IWorkflowEventStore>();
        // Recreate every provider handle. The regular actor fixture decorates the
        // original host's event store and is deliberately unsuitable after rotation.
        var takeover = new DurableWorkflowRuntime(new DurableCommandProcessor(events, pools),
            new DurableDefinitionRegistry(f.Structured, cold), f.Clock.TimeProvider,
            projectionStore: cold.GetRequiredService<IWorkflowProjectionStore>());
        await takeover.DriveAsync(f.Owner, DurableDriveMode.RequiredShared, f.Ct);
        var checkpoint = (await events.LoadCheckpointAsync(f.Owner, f.Ct)).Value;
        Assert.Equal(WorkflowInstanceStatus.Terminated, checkpoint.Status);
        var obligation = ConfirmationLease(checkpoint, token);
        if (cut == StoreCut.AfterAcceptance)
        {
            Assert.Equal("Released", obligation.LeasePhase);
            Assert.Equal(id.Value, obligation.AcceptedConfirmationId);
            Assert.Equal(f.Original, (await pools.GetReleaseEvidenceAsync(token, f.Ct)).Value.ReleasedTickets.OrderBy(t => t.PoolName));
            Assert.Equal(ResourcePoolStopConfirmationStatus.AlreadyConfirmed, await pools.ConfirmAndReleaseAsync(request, f.Ct));
            await takeover.DriveAsync(f.Owner, DurableDriveMode.RequiredShared, f.Ct);
            Assert.Equal(checkpoint.StreamVersion, (await events.LoadCheckpointAsync(f.Owner, f.Ct)).Value.StreamVersion);
        }
        else
        {
            Assert.Equal("Quarantined", obligation.LeasePhase);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Pools.ConfirmAndReleaseAsync(request, f.Ct));
            Assert.False((await pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
            Assert.Equal(f.Original, (await pools.ListPoolsAsync(f.Ct)).SelectMany(p => p.HeldTickets).OrderBy(t => t.PoolName));
            Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await pools.ConfirmAndReleaseAsync(request, f.Ct));
        }
    }
}
