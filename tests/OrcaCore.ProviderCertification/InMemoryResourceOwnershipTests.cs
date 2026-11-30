using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;
namespace OrcaCore.ProviderCertification;
public sealed class InMemoryResourceOwnershipTests
{
    [Theory]
    [ClassData<ResourceOwnershipCertification.Schedules>]
    public async Task ResourceOwnership_Protocol(ResourceOwnershipCertification.Case schedule)
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>(); var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await ResourceOwnershipCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance), null, schedule);
    }
}
