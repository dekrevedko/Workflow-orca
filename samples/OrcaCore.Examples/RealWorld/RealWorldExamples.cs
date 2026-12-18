using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Examples;

public static partial class RealWorldExamples
{
    private static readonly Dictionary<string, Func<CancellationToken, Task<string>>> Cases = new()
    {
        ["wholesale"] = Wholesale,
        ["pallets"] = Pallets,
        ["parcel-rate"] = ParcelRate,
        ["supplier-outage"] = SupplierOutage,
        ["catalog-import"] = CatalogImport,
        ["label-printer"] = LabelPrinter,
        ["checkout"] = Checkout,
        ["quote-timeout"] = QuoteTimeout,
        ["pickup-expiry"] = PickupExpiry,
        ["cancel-export"] = CancelExport,
        ["stock-retry"] = StockRetry,
        ["customs"] = Customs,
        ["delivery-proof"] = DeliveryProof,
        ["lab-report"] = LabReport,
        ["cutting-station"] = CuttingStation,
        ["payment-reminder"] = PaymentReminder,
        ["payout"] = Payout,
        ["payroll"] = Payroll,
        ["reconciliation"] = Reconciliation,
        ["meter-rollover"] = MeterRollover,
        ["stop-deployment"] = StopDeployment,
        ["lot-recall"] = LotRecall,
        ["freezer-alarm"] = OpenTicket,
        ["fulfillment"] = Fulfillment
    };

    public static IReadOnlyCollection<string> Names => Cases.Keys;

    public static async Task<string> RunAsync(string name, CancellationToken token)
    {
        if (!Cases.TryGetValue(name, out var run))
            throw new ArgumentException($"Unknown example '{name}'. Use --list for available names.", nameof(name));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        return await run(deadline.Token);
    }

    private static ServiceProvider Local()
    {
        var services = new ServiceCollection();
        services.AddTransient<PrintLabel>();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new()
            {
                MaxConcurrentExecutionPathsPerInstance = 3,
                StepThrottles = [StepExecutionThrottle.For<PrintLabel>(1)]
            },
            TransientPools = [TransientPoolDefinition.Create(Printer, 1)]
        });
        return services.BuildServiceProvider();
    }

    private static async Task<TOutput> RunLocal<TInput, TOutput>(
        EphemeralWorkflowDefinition<TInput, TOutput> definition, TInput input, string key, CancellationToken token)
    {
        await using var provider = Local();
        var handle = Registry(provider).Register(definition).GetHandleOrThrow();
        var start = await handle.StartOrGetAsync(input, StartIdempotencyKey.Create(key), token);
        return await start.WaitForOutputAsync(token);
    }

    private static IWorkflowDefinitionRegistry Registry(IServiceProvider services) =>
        services.GetRequiredService<IWorkflowDefinitionRegistry>();

    private static async Task<string> WithWorker(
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
                Pools = [DurableResourcePoolDefinition.Create(Cutter, 1, TimeSpan.FromMinutes(1))]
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

    private static async Task<WorkflowInstanceHandle<TOutput>> Start<TInput, TOutput>(
        IServiceProvider services, DurableWorkflowDefinition<TInput, TOutput> definition,
        TInput input, string key, CancellationToken token)
    {
        var workflow = Registry(services).Register(definition).GetHandleOrThrow();
        return (await workflow.StartOrGetAsync(input, StartIdempotencyKey.Create(key), token)).GetHandleOrThrow();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
