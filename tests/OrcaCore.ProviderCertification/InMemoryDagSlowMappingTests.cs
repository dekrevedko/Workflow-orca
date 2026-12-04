using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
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

    [Fact]
    public async Task DagScheduler_RetainsReceiptAcrossVersionConflict()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        using var ports = InMemoryProviderPorts.Create(clock.TimeProvider);
        var store = ports.EventStore;
        await DagRunCertification.RetainsReceiptAcrossVersionConflictAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            () => clock.Now, clock.Advance, null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DagScheduler_RenewsShortTurnWhileRemoteJoinQueues()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        using var ports = InMemoryProviderPorts.Create(clock.TimeProvider);
        var store = ports.EventStore;
        await DagRunCertification.RetainShortTurnWhileJoinQueuesAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            () => clock.Now, clock.Advance, null, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DagScheduler_VisitsEligibleRunsOncePerWave()
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = backing.GetRequiredService<IWorkflowEventStore>();
        await DagRunCertification.VisitsEligibleRunsOncePerWaveAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DagScheduler_RetainsReceiptAcrossCapacityDeferral()
    {
        await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = storage.GetRequiredService<IWorkflowEventStore>();
        await DagRunCertification.RetainsReceiptAcrossCapacityDeferralAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            TestContext.Current.CancellationToken);
    }
}
