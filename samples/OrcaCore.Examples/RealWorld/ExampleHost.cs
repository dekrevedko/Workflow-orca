using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Examples;

public static class ExampleHost
{
    public static ServiceProvider Local()
    {
        var services = new ServiceCollection();
        services.AddTransient<LabelPrinter.PrintLabel>();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new()
            {
                MaxConcurrentExecutionPathsPerInstance = 3,
                StepThrottles = [StepExecutionThrottle.For<LabelPrinter.PrintLabel>(1)]
            },
            TransientPools = [TransientPoolDefinition.Create(LabelPrinter.Printer, 1)]
        });
        return services.BuildServiceProvider();
    }

    public static async Task<TOutput> RunLocal<TInput, TOutput>(
        EphemeralWorkflowDefinition<TInput, TOutput> definition, TInput input, string key, CancellationToken token)
    {
        await using var provider = Local();
        var handle = Registry(provider).Register(definition).GetHandleOrThrow();
        var start = await handle.StartOrGetAsync(input, StartIdempotencyKey.Create(key), token);
        return await start.WaitForOutputAsync(token);
    }

    public static IWorkflowDefinitionRegistry Registry(IServiceProvider services) =>
        services.GetRequiredService<IWorkflowDefinitionRegistry>();

    public static async Task<string> WithWorker(
        Func<IServiceProvider, CancellationToken, Task<string>> run, CancellationToken token,
        Action<IServiceCollection>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Development
        });
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddOrcaCoreInMemoryDurableProvider();
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 3, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("examples"),
                Pools = [DurableResourcePoolDefinition.Create(CuttingStation.Cutter, 1, TimeSpan.FromMinutes(1))]
            }
        });
        configure?.Invoke(services);
        using var host = builder.Build();
        await host.StartAsync(token);
        try
        {
            return await run(host.Services, token);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    public static async Task<WorkflowInstanceHandle<TOutput>> Start<TInput, TOutput>(
        IServiceProvider services, DurableWorkflowDefinition<TInput, TOutput> definition,
        TInput input, string key, CancellationToken token)
    {
        var workflow = Registry(services).Register(definition).GetHandleOrThrow();
        return (await workflow.StartOrGetAsync(input, StartIdempotencyKey.Create(key), token)).GetHandleOrThrow();
    }

    public static WorkflowEventContract Signal(string name) =>
        WorkflowEventContract.Create(EventName.Create(name), EventContractVersion.Initial);

    public static async Task DeliverAsync(IWorkflowEventIngress ingress, WorkflowInboundEvent message, CancellationToken token)
    {
        var result = await ingress.AcceptAsync(message, token);
        if (result is WorkflowEventAcceptanceResult.Rejected rejected)
            throw new InvalidOperationException($"Event rejected by the workflow host: {rejected.Reason}.");
    }
}
