using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;
using Xunit.Sdk;

namespace OrcaCore.ProviderCertification;

/// <summary>Controls for the shared visit helper, run through the live quarantine schedule.</summary>
public sealed class ProtectedLeaseVisitTests
{
    // The first visit ends before the body enters, so no step has reported the instance yet.
    [Fact]
    public Task OneCommandVisits_ReachTheSameQuarantine() =>
        RunAsync(services => ResourceSettlementCertification.RunLiveConfirmationAsync(services, null, oneCommandVisits: true));

    // The admission and its continuation commit before the refusal, and a second visit would
    // succeed. That later progress must not hide the refusal.
    [Fact]
    public async Task RefusedEntry_IsNotResumed()
    {
        var refusals = 0;
        var error = await Assert.ThrowsAnyAsync<XunitException>(() => RunAsync(services =>
            ResourceSettlementCertification.RunLiveConfirmationAsync(services, null, refusedOnce: () => refusals++)));
        Assert.Equal(1, refusals);
        Assert.Contains("BudgetExhausted", error.Message, StringComparison.Ordinal);
    }

    // An early retry reports a refusal together with the progress made before it.
    [Fact]
    public async Task RefusalAfterProgress_IsNotResumed()
    {
        var refusal = new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
            "Retry eligibility is still pending.", CommittedProgress: true);
        Assert.Same(refusal, await ProtectedLeaseVisits.DriveAsync(null!, null!, null!, () => null,
            TestContext.Current.CancellationToken, prior: refusal));
    }

    private static async Task RunAsync(Func<Func<IServiceCollection>, Task> scenario)
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>();
        var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await scenario(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance));
    }
}
