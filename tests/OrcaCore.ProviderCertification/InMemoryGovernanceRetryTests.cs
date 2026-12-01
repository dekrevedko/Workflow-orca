using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryGovernanceRetryTests : GovernanceRetryCertificationTests, IAsyncLifetime
{
    private readonly ServiceProvider backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();

    protected override IServiceCollection CreateProviderServices()
    {
        var workflow = backing.GetRequiredService<IWorkflowEventStore>();
        var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        // Preserve all normal provider aliases, including the workflow/guard linkage.
        return new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance);
    }
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => backing.DisposeAsync();
}
