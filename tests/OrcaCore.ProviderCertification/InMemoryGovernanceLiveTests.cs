using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;
namespace OrcaCore.ProviderCertification;
public sealed class InMemoryGovernanceLiveTests
{
    [Theory]
    [Trait("AC", "AC-650")]
    [ClassData<DurableResourceGrantRaceCertification.LiveSchedules>]
    public Task Governance_LiveOwnership(DurableResourceGrantRaceCertification.LiveCase scenario) =>
        Run(f => DurableResourceGrantRaceCertification.LiveOwnershipAsync(f, null, scenario));
    private static async Task Run(Func<Func<IServiceCollection>, Task> scenario)
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>(); var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await scenario(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance));
    }
}
