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
    public async Task DagPressure_ClassifiesAllOutboxStatesByLane()
    {
        using var ports = InMemoryProviderPorts.Create();
        await DagRunCertification.ExactDagPressureAsync(ports.EventStore, ports.OutboxStore, TestContext.Current.CancellationToken);
    }
}
