using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceOwnershipCertification
{
    internal static async Task RecoverMissingProofAsync(CancellationToken ct)
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflows = backing.GetRequiredService<IWorkflowEventStore>();
        var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await using var f = new Fixture(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflows.GetType(), workflows).AddSingleton(governance.GetType(), governance), ct);
        await f.InitializeAsync(null);
        var gate = new Capture(DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed, f);
        await Assert.ThrowsAsync<Cut>(() => f.Runtime(f.Host, gate).StartOrGetAsync<string, int>(f.Partition.Value + "-missing-proof",
            f.Definition.DefinitionId, f.Definition.DefinitionVersion, "start", ct));
        await f.BindAsync(gate.Facts[0]);
        Assert.Equal(2, f.Original.Length);
        var original = gate.Facts[^1];
        Assert.Equal(1, await f.ConfirmationCountAsync());

        // Reproduce the retained state from the historical R03 writer experiment.
        // Only X is due for review. Keep both live tickets and the workflow journal.
        await f.Pools.ExpireTicketsAsync(DateTimeOffset.UtcNow.AddMinutes(90), ct);
        await EditAsync(governance, f.Partition, state =>
        {
            Assert.True(state.Remove("ReservationProvenance"));
            Assert.True(state.Remove("OwnershipConfirmations"));
        }, ct);
        var damaged = await governance.LoadLatestAsync(f.Partition, ct);

        await using var replacement = f.Actor();
        var pools = replacement.GetRequiredService<IResourcePoolStore>();
        var ownership = Assert.IsAssignableFrom<IDurableResourceLeaseOwnershipStore>(pools);
        var tickets = (await pools.ListPoolsAsync(ct)).SelectMany(p => p.HeldTickets).OrderBy(t => t.PoolName).ToArray();
        Assert.Equal(f.Original.Select(t => t.TicketId), tickets.Select(t => t.TicketId));
        Assert.True(tickets.Single(t => t.PoolName == "X").ReviewMarked);
        Assert.False(tickets.Single(t => t.PoolName == "Y").ReviewMarked);
        Assert.Equal(0, await f.ConfirmationCountAsync());
        AssertHead(damaged, await governance.LoadLatestAsync(f.Partition, ct), "R03.ColdReadPreservesMissingProof");

        var version = f.Checkpoint.StreamVersion.Value;
        var confirmed = await InstanceOwnerTests.UnderGrantAsync(f.Events, f.Instance, async () =>
        {
            Assert.Null(await ownership.ConfirmOwnershipAsync(f.Owner, version - 1, f.Original, ct));
            AssertHead(damaged, await governance.LoadLatestAsync(f.Partition, ct), "R03.StaleConfirmationRejected");
            return await ownership.ConfirmOwnershipAsync(f.Owner, version, f.Original, ct);
        }, ct);
        Assert.NotNull(confirmed);
        Assert.True(confirmed.Created);
        Assert.Equal(damaged.Version + 1, confirmed.Proof.Position.Version);
        Assert.True(confirmed.Proof.Position.Version > original.GovernanceVersion);
        Assert.Equal(1, await f.ConfirmationCountAsync());
        Assert.Equal(0, f.Body.Calls);
        await f.CompleteAsync();
    }
}

public sealed class ResourceOwnershipRecoveryTests
{
    [Fact]
    public Task MissingProofRequiresFreshConfirmation() =>
        ResourceOwnershipCertification.RecoverMissingProofAsync(TestContext.Current.CancellationToken);
}
