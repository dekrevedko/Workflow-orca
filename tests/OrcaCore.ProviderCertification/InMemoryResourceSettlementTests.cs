using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;
namespace OrcaCore.ProviderCertification;
public sealed class InMemoryResourceSettlementTests
{
    [Theory]
    [ClassData<ResourceSettlementCertification.Schedules>]
    public async Task ResourceSettlement_Protocol(ResourceSettlementCertification.Case schedule)
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>(); var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await ResourceSettlementCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance), null, schedule);
    }

    [Theory]
    [Trait("AC", "AC-673")]
    [Trait("AC", "AC-675")]
    [InlineData(ResourceSettlementCertification.DispositionCut.FirstWins)]
    [InlineData(ResourceSettlementCertification.DispositionCut.SecondWins)]
    [InlineData(ResourceSettlementCertification.DispositionCut.RejectLive)]
    [InlineData(ResourceSettlementCertification.DispositionCut.RejectOldGrant)]
    [InlineData(ResourceSettlementCertification.DispositionCut.SubstitutedCheckpoint)]
    [InlineData(ResourceSettlementCertification.DispositionCut.SubstitutedClose)]
    [InlineData(ResourceSettlementCertification.DispositionCut.DeadlineBeforeTombstone)]
    [InlineData(ResourceSettlementCertification.DispositionCut.WorkerCapability)]
    public async Task ProtectedDisposition_RequiresExactAuthorityAndRecovery(ResourceSettlementCertification.DispositionCut schedule)
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>(); var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await ResourceSettlementCertification.VerifyDispositionAsync(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance), null, schedule);
    }
}
