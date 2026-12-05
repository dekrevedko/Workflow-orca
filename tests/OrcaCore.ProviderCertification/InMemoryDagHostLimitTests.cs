using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryDagHostLimitTests
{
    [Fact]
    public async Task DagScheduler_RespectsReplacementLimitWithoutReleasingParkedSlots()
    {
        await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = storage.GetRequiredService<IWorkflowEventStore>();
        await DagRunCertification.LowerHostLimitPreservesExistingSlotsAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            TestContext.Current.CancellationToken);
    }
}
