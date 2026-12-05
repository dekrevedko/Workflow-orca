using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryDagAuthoredOrderTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DagScheduler_AdmitsSimultaneousReadyRootsInAuthoredOrder(bool secondHost)
    {
        await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = storage.GetRequiredService<IWorkflowEventStore>();
        await DagRunCertification.AuthoredReadyOrderAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            secondHost, TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_DiscardsHigherMappingWhenLowerOrdinalBecomesReady() =>
        DagRunCertification.LowerReadyInvalidatesHigherMappingAsync(
            new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), TestContext.Current.CancellationToken);
}
