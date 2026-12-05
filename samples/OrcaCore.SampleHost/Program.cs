using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.SampleHost;

/// <summary>
/// The minimal way to run OrcaCore inside a .NET Generic Host.
/// </summary>
/// <remarks>
/// The application explicitly chooses one provider role and one engine role. The durable engine
/// owns its hosted continuation, timer, and operational loops; no catch-all registration or
/// implicit workflow mode is involved.
/// </remarks>
public static class SampleHostApplication
{
    public static IHost Build(string[] args) => Build(args, includeExample: false);

    internal static IHost Build(string[] args, bool includeExample)
    {
        var builder = Host.CreateApplicationBuilder(args);
        var catalog = builder.Services
            .AddOrcaCoreInMemoryDurableProvider()
            .AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions
                {
                    MaxConcurrentExecutionPathsPerInstance = 32,
                    StepThrottles = Array.Empty<StepExecutionThrottle>()
                },
                ResourcePools = new DurableResourcePoolOptions
                {
                    PartitionId = ResourceGovernancePartitionId.Create("sample"),
                    Pools = includeExample ? [ApprovalExample.Pool] : []
                }
            });
        if (includeExample)
            ApprovalExample.Configure(builder.Services, catalog);

        return builder.Build();
    }
}

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var runExample = args.Contains("--approval-example", StringComparer.Ordinal);
        if (!runExample)
        {
            await SampleHostApplication.Build(args).RunAsync().ConfigureAwait(false);
            return;
        }

        var hostArgs = args.Where(arg => arg != "--approval-example").ToArray();
        using var host = SampleHostApplication.Build(hostArgs, includeExample: true);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await ApprovalExample.RunAsync(host, budget.Token).ConfigureAwait(false);
    }
}
