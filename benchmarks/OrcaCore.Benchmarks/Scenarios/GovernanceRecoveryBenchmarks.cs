using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Benchmarks.Fixtures;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Benchmarks.Scenarios;

[MemoryDiagnoser]
public class GovernanceRecoveryBenchmarks
{
    private static readonly ResourcePoolName Pool = ResourcePoolName.Create("jobs");
    private ServiceProvider storage = null!;
    private ServiceProvider reader = null!;
    private IDurableResourcePoolManagement management = null!;

    [Params(8, 128, 512)]
    public int Receipts { get; set; }

    [Params(false, true)]
    public bool Warm { get; set; }

    [GlobalSetup]
    public async Task SeedAsync()
    {
        storage = ProviderBenchmarkFixtures.CreateServices();
        await using var writer = CreateReader();
        var pools = writer.GetRequiredService<IDurableResourcePoolManagement>();
        for (var i = 0; i < Receipts; i++)
        {
            var result = await pools.ResizeAsync(Pool, 2 + i % 2, ResourcePoolOperationId.Create($"resize-{i}"));
            if (result is not DurableResourcePoolResizeResult.Applied)
                throw new InvalidOperationException("Failed to seed resize history.");
        }
    }

    private ServiceProvider CreateReader()
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreInMemoryDurableProvider();
        services.AddSingleton(storage.GetRequiredService<IDurableResourceGovernanceStore>());
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("bench"),
                Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromMinutes(1))]
            }
        });
        return services.BuildServiceProvider();
    }

    [IterationSetup]
    public void Setup() => SetupAsync().GetAwaiter().GetResult();

    private async Task SetupAsync()
    {
        reader = CreateReader();
        management = reader.GetRequiredService<IDurableResourcePoolManagement>();
        if (Warm) await ReadHead();
    }

    [Benchmark]
    public async Task<int> ReadHead()
    {
        var snapshot = await management.GetAsync(Pool);
        if (snapshot.ConfiguredCapacity != 2 + (Receipts - 1) % 2 || snapshot.ReservedUnits != 0)
            throw new InvalidOperationException("Recovered pool state differs from the last resize.");
        return snapshot.ConfiguredCapacity;
    }

    [IterationCleanup]
    public void Cleanup() => CleanupAsync().GetAwaiter().GetResult();

    private async Task CleanupAsync() => await reader.DisposeAsync();

    [GlobalCleanup]
    public async Task DisposeAsync() => await storage.DisposeAsync();
}
