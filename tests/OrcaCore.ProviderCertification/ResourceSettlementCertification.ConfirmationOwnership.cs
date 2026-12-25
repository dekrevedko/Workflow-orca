using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    public static async Task ConfirmWhileOwnedAsync(Func<IServiceCollection> services, Type? providerType, bool cancelAfterAcceptance)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var f = new Fixture(services, deadline.Token, Case.TerminationRetiresReadyAdmission, TimeSpan.FromHours(2));
        await f.InitializeAsync(providerType);
        var actor = f.Actor();
        await PrepareRequiredAdmissionAsync(f, actor);
        await QueueRivalAsync(f);
        Assert.Equal(DurableCommandOutcome.Committed, (await actor.Processor.ProcessAsync(new TerminateWorkflowCommand
        { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
        await AssertQuarantinedAsync(f);
        var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        var id = StopConfirmationId.Create("owner-" + f.Partition.Value);
        var before = await f.VersionAsync();
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(f.EventStore);

        async Task<bool> PendingAsync() => await authority.UpdateAuthorityAsync(f.Owner.Value,
            (row, _) => row.PendingConfirmations.Contains(token.Value), f.Ct);

        // A cold start before acceptance has no authority to infer a stop.
        Assert.Equal(0, await f.Root().GetRequiredService<DurableResourceLeaseRecovery>().ReconcileReleaseGapsAsync(f.Owner, f.Ct));
        Assert.False(await PendingAsync());
        Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
        Assert.Empty(await f.TicketsAsync(f.Rival));
        Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);

        await using (var held = await DurableInstanceOwner.TryTakeAsync(actor.CommandRuntime, f.Owner, InstanceControl.None, f.Ct))
        {
            Assert.NotNull(held);
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(f.Ct);
            var gate = new ConfirmationGovernanceGate((ICheckpointGuardedResourceGovernanceStore)f.Governance);
            await using var confirming = ConfirmationRoot(f, services, null,
                new ConfirmationEventView { Inner = f.EventStore }, gate);
            var caller = confirming.GetRequiredService<IDurableResourceLeaseRecovery>();
            if (cancelAfterAcceptance)
            {
                gate.After = result =>
                {
                    Assert.IsType<ResourceGovernanceAppendResult.Committed>(result);
                    interrupted.Cancel();
                    return Task.FromCanceled(interrupted.Token);
                };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    caller.ConfirmProtectedWorkStoppedAsync(token, id, interrupted.Token).AsTask());
            }
            else
            {
                gate.Before = (_, _) =>
                {
                    interrupted.Cancel();
                    return Task.FromCanceled(interrupted.Token);
                };
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    caller.ConfirmProtectedWorkStoppedAsync(token, id, interrupted.Token).AsTask());
                Assert.False(await PendingAsync());
                Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
                gate.Before = null;
                Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
                    await caller.ConfirmProtectedWorkStoppedAsync(token, id, f.Ct));
            }

            var version = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
            var receipt = (await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).Value;
            Assert.Equal(id, receipt.ConfirmationId);
            Assert.Equal(f.Original.Select(ConfirmationTicket), receipt.ReleasedTickets.OrderBy(t => t.PoolName).Select(ConfirmationTicket));
            var reader = f.Root().GetRequiredService<IDurableResourceLeaseRecovery>();
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await reader.ConfirmProtectedWorkStoppedAsync(token, id, f.Ct));
            var alternative = StopConfirmationId.Create("alternative-" + f.Partition.Value);
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await reader.ConfirmProtectedWorkStoppedAsync(token, alternative, f.Ct));
            Assert.False((await f.Pools.GetConfirmationBindingAsync(alternative, f.Ct)).HasValue);
            var rivalToken = LeaseProtectionToken.Parse(Assert.Single(DurableExecutionEnvelopeV2.Deserialize(
                (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Payload).OwnedObligations,
                row => row.Kind == DurableOwnedObligationKind.Resource).ProtectionToken!);
            Assert.NotEqual(token, rivalToken);
            Assert.Equal(ProtectedWorkStopConfirmationStatus.ConfirmationConflict,
                await reader.ConfirmProtectedWorkStoppedAsync(rivalToken, id, f.Ct));
            Assert.Equal(version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.True(await PendingAsync());
            Assert.Equal(before, await f.VersionAsync());
            Assert.Equal("Quarantined", ConfirmationLease(await f.CheckpointAsync(), token).LeasePhase);
            Assert.True(await authority.UpdateAuthorityAsync(f.Owner.Value, (row, now) => row.Owns(held.Grant, now), f.Ct));
            Assert.Empty(await f.TicketsAsync(f.Owner));
            Assert.Equal(2, (await f.TicketsAsync(f.Rival)).Length);
        }

        Assert.False(await authority.UpdateAuthorityAsync(f.Owner.Value, (row, now) => row.CanMaintain(now), f.Ct));
        var successor = await f.TicketsAsync(f.Rival);
        var staleActor = f.Actor();
        await using var stale = await DurableInstanceOwner.TryTakeAsync(staleActor.CommandRuntime, f.Owner, InstanceControl.None, f.Ct);
        Assert.NotNull(stale);
        await InstanceOwnerTests.ExpireOwnerAsync(f.EventStore, f.Owner, f.Ct);
        var fresh = f.Actor();
        await fresh.Runtime.DriveAsync(f.Owner, f.Ct);
        var checkpoint = await f.CheckpointAsync();
        Assert.Equal(WorkflowInstanceStatus.Terminated, checkpoint.Status);
        Assert.Equal(id.Value, ConfirmationLease(checkpoint, token).AcceptedConfirmationId);
        Assert.False(await PendingAsync());
        Assert.False(await authority.UpdateAuthorityAsync(f.Owner.Value, (row, now) => row.Owns(stale.Grant, now), f.Ct));
        var after = await f.VersionAsync();
        Assert.Equal(before.Value + 1, after.Value);
        await f.Actor().Runtime.DriveAsync(f.Owner, f.Ct);
        Assert.Equal(after, await f.VersionAsync());
        Assert.Equal(successor, await f.TicketsAsync(f.Rival));
        Assert.Equal(0, f.OwnerCalls);
    }
}
