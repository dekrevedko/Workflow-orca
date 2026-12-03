using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Providers.InMemory;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryDagSlowMappingTests
{
    [Fact]
    public async Task DagScheduler_SlowMapperHoldsNoTurnAcrossProviderDeadline()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        using var ports = InMemoryProviderPorts.Create(clock.TimeProvider);
        var store = ports.EventStore;
        var provider = new ServiceCollection()
            .AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(store.GetType(), store);
        await DagRunCertification.SlowMappingDoesNotHoldTurnAsync(
            provider, () => clock.Now, clock.Advance, null, TestContext.Current.CancellationToken);
    }
}
