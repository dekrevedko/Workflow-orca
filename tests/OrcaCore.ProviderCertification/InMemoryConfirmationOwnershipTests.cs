using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryConfirmationOwnershipTests
{
    [Fact]
    public async Task ConfirmationOwnership_RepairSurvivesCallerLoss()
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>();
        var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await ResourceSettlementCertification.ConfirmWhileOwnedAsync(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance), null);
    }
}
