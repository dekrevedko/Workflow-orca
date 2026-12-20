using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;
namespace OrcaCore.ProviderCertification;
public sealed class InMemoryResourceQueueResizeTests
{
    [Theory]
    [Trait("AC", "AC-651")]
    [ClassData<DurableResourceGrantRaceCertification.ColdOwnershipSchedules>]
    public Task Governance_ColdOwnership(bool resize, bool deadline, bool reserveFirst) =>
        Run(f => DurableResourceGrantRaceCertification.ColdOwnershipAsync(f, null, resize, deadline, reserveFirst));

    [Theory]
    [ClassData<DurableResourceGrantRaceCertification.QueueResizeSchedules>]
    public Task ResourceQueueResize_MixedPool(DurableResourceGrantRaceCertification.QueueResizeCase schedule) =>
        Run(f => DurableResourceGrantRaceCertification.QueueResizeAsync(f, null, schedule));
    [Fact]
    public Task ResourceResize_GrantsEligiblePartitionQueue() => Run(f => DurableResourceGrantRaceCertification.ResizeQueueAsync(f, null));
    [Theory]
    [InlineData(DurableResourceGrantRaceCertification.ResizeRace.BlockedHead)]
    [InlineData(DurableResourceGrantRaceCertification.ResizeRace.OwnerCancels)]
    [InlineData(DurableResourceGrantRaceCertification.ResizeRace.HolderReleases)]
    public Task ResourceResize_FifoRace(DurableResourceGrantRaceCertification.ResizeRace schedule) =>
        Run(f => DurableResourceGrantRaceCertification.ResizeRaceAsync(f, null, schedule));
    private static async Task Run(Func<Func<IServiceCollection>, Task> scenario)
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>(); var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await scenario(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance));
    }
}
