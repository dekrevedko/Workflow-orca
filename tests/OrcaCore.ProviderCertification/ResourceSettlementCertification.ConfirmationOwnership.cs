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
    public static async Task ConfirmWhileOwnedAsync(Func<IServiceCollection> services, Type? providerType)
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
            var caller = f.Root().GetRequiredService<IDurableResourceLeaseRecovery>();
            Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
                await caller.ConfirmProtectedWorkStoppedAsync(token, id, f.Ct));
            var reader = f.Root().GetRequiredService<IDurableResourceLeaseRecovery>();
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await reader.ConfirmProtectedWorkStoppedAsync(token, id, f.Ct));
            Assert.True(await PendingAsync());
            Assert.Equal(before, await f.VersionAsync());
            Assert.Equal("Quarantined", ConfirmationLease(await f.CheckpointAsync(), token).LeasePhase);
            Assert.True(await authority.UpdateAuthorityAsync(f.Owner.Value, (row, now) => row.Owns(held.Grant, now), f.Ct));
            Assert.Empty(await f.TicketsAsync(f.Owner));
            Assert.Equal(2, (await f.TicketsAsync(f.Rival)).Length);
        }

        var successor = await f.TicketsAsync(f.Rival);
        var fresh = f.Actor();
        await fresh.Runtime.DriveAsync(f.Owner, f.Ct);
        var checkpoint = await f.CheckpointAsync();
        Assert.Equal(WorkflowInstanceStatus.Terminated, checkpoint.Status);
        Assert.Equal(id.Value, ConfirmationLease(checkpoint, token).AcceptedConfirmationId);
        Assert.False(await PendingAsync());
        Assert.Equal(successor, await f.TicketsAsync(f.Rival));
    }
}
