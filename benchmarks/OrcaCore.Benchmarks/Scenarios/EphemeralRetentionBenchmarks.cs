using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;

namespace OrcaCore.Benchmarks.Scenarios;

[MemoryDiagnoser]
public class EphemeralRetentionBenchmarks
{
    private const int Capacity = 16;
    private ServiceProvider services = null!;
    private WorkflowInstanceHandle[] pending = null!;

    [Params(8, 64)]
    public int Waits { get; set; }

    [IterationSetup]
    public void Setup() => SetupAsync().GetAwaiter().GetResult();

    private async Task SetupAsync()
    {
        var workflow = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n)
            .Wait(WorkflowEventContract.Create(EventName.Create("Resume"), EventContractVersion.Initial),
                s => CorrelationId.Create($"key-{s.Value}"))
            .End().Build();
        var collection = new ServiceCollection();
        collection.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            TerminalRetention = EphemeralTerminalRetentionPolicy.Create(
                Capacity, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10)),
            TransientPools = []
        }).AddWorkflow(workflow);
        services = collection.BuildServiceProvider();
        var definition = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(workflow.Reference);
        pending = new WorkflowInstanceHandle[Waits];
        for (var i = 0; i < Waits; i++)
        {
            var start = await definition.StartOrGetAsync(i, StartIdempotencyKey.Create($"wait-{i}"));
            pending[i] = start.GetHandleOrThrow();
            if ((await pending[i].GetSnapshotAsync()).ActiveWaits.Count != 1)
                throw new InvalidOperationException("Expected one active wait.");
        }
    }

    [Benchmark]
    public async Task CancelAndSettleBatch()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var handle in pending)
        {
            if (await handle.RequestCancellationAsync(timeout.Token) != WorkflowCancellationRequestStatus.Requested)
                throw new InvalidOperationException("Wait cancellation was rejected.");
            await handle.WaitForSettlementAsync(timeout.Token);
        }
    }

    [IterationCleanup]
    public void Cleanup() => CleanupAsync().GetAwaiter().GetResult();

    private async Task CleanupAsync()
    {
        try
        {
            var final = await pending[^1].GetSnapshotAsync();
            if (final.Status != WorkflowInstanceStatus.Cancelled || final.ActiveWaits.Count != 0)
                throw new InvalidOperationException("Cancellation left an active wait.");
            if (Waits <= Capacity) return;
            try
            {
                await pending[0].GetSnapshotAsync();
                throw new InvalidOperationException("Oldest cancelled workflow was retained above capacity.");
            }
            catch (WorkflowInstanceNotFoundException) { }
        }
        finally { await services.DisposeAsync(); }
    }
}
