using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Examples;

internal static class StructuredExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var parallel = Workflow.Ephemeral<Summary>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => new Summary(value, [], false))
            .Parallel<int>(branches => branches
                .Branch<int>(AuthoredBranchId.Create("double"), state => state.Value.Value,
                    branch => branch.Return(state => state.Value * 2))
                .Branch<int>(AuthoredBranchId.Create("increment"), state => state.Value.Value,
                    branch => branch.Return(state => state.Value + 1)))
            .WhenAll((parent, results) => parent.Value with { Values = results.Select(result => result.Result).ToArray() })
            .End(state => state.Value.Values).Build();

        var outcomes = Workflow.Ephemeral<Summary>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => new Summary(value, [], false))
            .Parallel<int>(branches => branches
                .Branch<int>(AuthoredBranchId.Create("available"), state => state.Value.Value,
                    branch => branch.Return(state => state.Value))
                .Branch<int>(AuthoredBranchId.Create("unavailable"), state => state.Value.Value,
                    branch => branch.Then(_ => ValueTask.FromException(new InvalidOperationException("Unavailable")))
                        .Return(state => state.Value)))
            .WhenAllOutcomes((parent, results) => parent.Value with
            {
                Values = results.OfType<BranchOutcome<int>.Succeeded>().Select(result => result.Result).ToArray(),
                FailedBranches = results.Count(result => result is BranchOutcome<int>.Failed)
            })
            .If(state => state.Value.FailedBranches > 0, then => then.Then(context =>
            {
                context.ReplaceState(context.State with { NeedsReview = true });
                return ValueTask.CompletedTask;
            }))
            .End(state => state.Value).Build();

        var fanout = Workflow.Durable<Summary>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int[]>(items => new Summary(0, items, false))
            .ForEach<int, int, int>(state => state.Value.Values, ForEachOptions.Create(maxItems: 3, maxConcurrency: 2),
                item => item.Item, body => body.Return(state => state.Value * 10))
            .WhenAll((parent, results) => parent.Value with { Values = results.Select(result => result.Result).ToArray() })
            .End(state => state.Value.Values).Build();

        var ephemeralServices = new ServiceCollection();
        ephemeralServices.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] }, TransientPools = []
        }).AddWorkflow(parallel).AddWorkflow(outcomes);
        await using var ephemeral = ephemeralServices.BuildServiceProvider();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Services.AddOrcaCoreInMemoryDurableProvider();
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("structured-example"), Pools = [] }
        }).AddWorkflow(fanout);
        using var host = builder.Build();
        await host.StartAsync(token);
        try
        {
            var ephemeralRegistry = ephemeral.GetRequiredService<IWorkflowDefinitionRegistry>();
            var durableRegistry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
            var first = (await ephemeralRegistry.GetRequiredHandle(parallel.Reference).StartOrGetAsync(4,
                StartIdempotencyKey.Create("parallel-example"), token)).GetHandleOrThrow();
            var second = (await ephemeralRegistry.GetRequiredHandle(outcomes.Reference).StartOrGetAsync(4,
                StartIdempotencyKey.Create("outcomes-example"), token)).GetHandleOrThrow();
            var third = (await durableRegistry.GetRequiredHandle(fanout.Reference).StartOrGetAsync(new[] { 3, 1, 2 },
                StartIdempotencyKey.Create("foreach-example"), token)).GetHandleOrThrow();
            var joined = await first.WaitForOutputAsync(token);
            var reviewed = await second.WaitForOutputAsync(token);
            var ordered = await third.WaitForOutputAsync(token);
            if (!joined.SequenceEqual([8, 5]) || !reviewed.Values.SequenceEqual([4]) || reviewed.FailedBranches != 1 || !reviewed.NeedsReview ||
                !ordered.SequenceEqual([30, 10, 20]))
                throw new InvalidOperationException("Structured workflow output did not match the expected results.");
            Console.WriteLine("Parallel [8, 5], one successful branch [4], one failure requires review, ForEach [30, 10, 20].");
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    private sealed record Summary(int Value, int[] Values, bool NeedsReview, int FailedBranches = 0);
}
