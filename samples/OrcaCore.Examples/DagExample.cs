using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Examples;

internal static class DagExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var increment = Workflow.Durable<int>(DefinitionId.Parse("0198df32-5ae4-7000-8000-000000000101"), DefinitionVersion.Initial)
            .Init<NodeInput>(input => input.Value)
            .End(state => new NodeOutput(state.Value + 1))
            .Build();

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Development
        });
        var services = builder.Services;
        services.AddOrcaCoreInMemoryDurableProvider();
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("dag-example"), Pools = [] }
        }).AddWorkflow(increment);
        services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });

        using var host = builder.Build();
        await host.StartAsync(token);
        try
        {
            var graph = OrcaCore.Dag.Dag.Define<RunInput>(
                DefinitionId.Parse("0198df32-5ae4-7000-8000-000000000102"), DefinitionVersion.Initial);
            var first = graph.Node(DagNodeId.Create("first"), increment.Reference)
                .MapInput(context => new NodeInput(context.RunInput.Value));
            var second = graph.Node(DagNodeId.Create("second"), increment.Reference)
                .DependsOn(first).MapInput(context => new NodeInput(context.OutputOf(first).Value));
            var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>()
                .Register(graph.Build()).GetHandleOrThrow();
            var run = (await definition.StartOrGetAsync(new RunInput(40),
                StartIdempotencyKey.Create("dag-example"), token)).GetHandleOrThrow();
            var terminal = await run.WaitForTerminalAsync(token);
            if (terminal.Status != DagRunStatus.Succeeded ||
                await run.GetOutputAsync(second, token) is not DagNodeOutputResult<NodeOutput>.Available { Output.Value: 42 })
                throw new InvalidOperationException("The DAG did not produce the expected output of 42.");
            Console.WriteLine("DAG dependent output: 42");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private sealed record RunInput(int Value);
    private sealed record NodeInput(int Value);
    private sealed record NodeOutput(int Value);
}
