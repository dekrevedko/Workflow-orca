using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryCreationTimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawProjection_RetainsCreationAcrossColdLifecycle(bool legacy)
    {
        await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = storage.GetRequiredService<IWorkflowEventStore>();
        await DurableCreationTimeCertification.ColdLifecycleAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            legacy, TestContext.Current.CancellationToken);
    }
}
