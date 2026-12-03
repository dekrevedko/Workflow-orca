using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryDagFanOutTests
{
    [Fact]
    public Task DagScheduler_DoesNotLookAheadAcrossLargeFanOut() =>
        DagRunCertification.NoLookAheadAcrossLargeFanOutAsync(
            new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), TestContext.Current.CancellationToken);
}
