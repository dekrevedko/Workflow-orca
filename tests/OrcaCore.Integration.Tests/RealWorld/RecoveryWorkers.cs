using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

internal sealed class RecoveryWorkers<TInput, TOutput> : IAsyncDisposable
{
    private readonly JobDatabase database;
    private readonly DurableWorkflowDefinition<TInput, TOutput> definition;
    private readonly Action<IServiceCollection>? configure;
    private readonly List<IHost> workers = [];
    private readonly DurableResourcePoolOptions poolOptions;

    internal RecoveryWorkers(JobDatabase database, DurableWorkflowDefinition<TInput, TOutput> definition,
        Action<IServiceCollection>? configure = null, DurableResourcePoolOptions? poolOptions = null)
    {
        this.database = database;
        this.definition = definition;
        this.configure = configure;
        this.poolOptions = poolOptions ?? new DurableResourcePoolOptions
        {
            PartitionId = ResourceGovernancePartitionId.Create("recovery-examples"), Pools = []
        };
    }

    internal async Task<IHost> AddAsync(CancellationToken token, Action<IServiceCollection>? configureIngress = null)
    {
        var builder = database.Builder();
        if (configureIngress is not null)
        {
            configureIngress(builder.Services);
            builder.Services.AddOrcaCoreDurableEventIngress();
        }
        else
        {
            configure?.Invoke(builder.Services);
            builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
                ResourcePools = poolOptions
            }).AddWorkflow(definition);
        }

        var host = builder.Build();
        workers.Add(host);
        await host.StartAsync(token);
        return host;
    }

    internal async Task RemoveAsync(IHost worker, TimeSpan? stopBudget = null)
    {
        using var deadline = new CancellationTokenSource(stopBudget ?? TimeSpan.FromSeconds(10));
        try { await worker.StopAsync(deadline.Token); }
        finally
        {
            workers.Remove(worker);
            worker.Dispose();
        }
    }

    internal async Task<WorkflowInstanceHandle<TOutput>> StartAsync(
        IHost worker, TInput input, string key, CancellationToken token)
    {
        var registry = worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var result = await registry.GetRequiredHandle(definition.Reference)
            .StartOrGetAsync(input, StartIdempotencyKey.Create(key), token);
        return result.GetHandleOrThrow();
    }

    internal async Task<WorkflowInstanceHandle<TOutput>> ReopenAsync(
        IHost worker, InstanceId id, CancellationToken token)
    {
        return await worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(definition.Reference).GetInstanceAsync(id, token);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in workers.ToArray())
        {
            await RemoveAsync(worker);
        }
    }
}
