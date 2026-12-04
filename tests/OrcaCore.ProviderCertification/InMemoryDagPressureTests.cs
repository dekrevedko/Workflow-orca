using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class InMemoryDagPressureCollection
{
    public const string Name = "InMemory DAG pressure gauges";
}

[Collection(InMemoryDagPressureCollection.Name)]
public sealed class InMemoryDagPressureTests
{
    [Fact]
    public async Task DagScheduler_PublicRemoteCancellationRetiresLiveLane()
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = backing.GetRequiredService<IWorkflowEventStore>();
        await DagRunCertification.CancelsParkedDagFromAnotherHostAndRetiresLiveLaneAsync(
            () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DagPressure_ClassifiesAllOutboxStatesByLane()
    {
        using var ports = InMemoryProviderPorts.Create();
        await DagRunCertification.ExactDagPressureAsync(ports.EventStore, ports.OutboxStore, TestContext.Current.CancellationToken);
    }
}
