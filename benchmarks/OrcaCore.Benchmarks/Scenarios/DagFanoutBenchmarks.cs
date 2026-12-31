using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Benchmarks.Scenarios;

[MemoryDiagnoser]
public class DagFanoutBenchmarks
{
    private IHost host = null!;
    private DagDefinitionHandle<int> definition = null!;
    private DagNodeRef<int> join = null!;

    [Params(2, 8, 32)]
    public int Width { get; set; }

    [IterationSetup]
    public void Setup() => SetupAsync().GetAwaiter().GetResult();

    private async Task SetupAsync()
    {
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).End(s => s.Value + 1).Build();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Logging.ClearProviders();
        builder.Services.AddOrcaCoreInMemoryDurableProvider();
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("dag"), Pools = [] }
        }).AddWorkflow(child);
        builder.Services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 4 });
        host = builder.Build();
        var graph = OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var roots = Enumerable.Range(0, Width)
            .Select(i => graph.Node(DagNodeId.Create($"child-{i}"), child.Reference).MapInput(c => c.RunInput + i))
            .ToArray();
        join = graph.Node(DagNodeId.Create("join"), child.Reference)
            .DependsOn(roots).MapInput(c => roots.Sum(node => c.OutputOf(node)));
        definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
        await host.StartAsync();
    }

    [Benchmark]
    public async Task<int> ExecuteAndJoin()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        var run = (await definition.StartOrGetAsync(0, StartIdempotencyKey.Create("fanout"), token)).GetHandleOrThrow();
        var settled = await run.WaitForTerminalAsync(token);
        if (settled.Status != DagRunStatus.Succeeded || settled.Nodes.Count != Width + 1 ||
            await run.GetOutputAsync(join, token) is not DagNodeOutputResult<int>.Available result ||
            result.Output != Width * (Width + 1) / 2 + 1)
            throw new InvalidOperationException("DAG did not join all child outputs.");
        return result.Output;
    }

    [IterationCleanup]
    public void Cleanup() => CleanupAsync().GetAwaiter().GetResult();

    private async Task CleanupAsync()
    {
        try { await host.StopAsync(TimeSpan.FromSeconds(10)); }
        finally { host.Dispose(); }
    }
}
