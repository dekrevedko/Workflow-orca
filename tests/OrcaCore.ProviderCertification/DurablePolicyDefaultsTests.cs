using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-691")]
public sealed class DurablePolicyDefaultsTests
{
    [Fact]
    public async Task EmptyInboxDoesNotAllocateTheConfiguredBatch()
    {
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(root.GetRequiredService<IWorkflowEventStore>()),
            new DurableDefinitionRegistry(root), TimeProvider.System);
        var pump = new DurableInboxContinuationPump(root.GetRequiredService<IWorkflowInboxStore>(),
            root.GetRequiredService<IWorkflowProjectionStore>(), runtime);
        Assert.Equal(0, await pump.PumpOnceAsync(int.MaxValue, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 6)]
    [InlineData(5, 48)]
    [InlineData(6, 60)]
    [InlineData(int.MaxValue, 60)]
    public void IndependentFailurePoliciesShareCappedDelayArithmetic(int attempt, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), DurableFailureBackoff.ForAttempt(TimeSpan.FromSeconds(3), attempt));
        Assert.Equal(TimeSpan.FromMinutes(1), DurableFailureBackoff.ForAttempt(TimeSpan.MaxValue, attempt));
    }

    [Fact]
    public void DirectOutboxLeaseAndInboxPolicyKeepTheirOwnDefaults()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), OutboxClaimRequest.DirectLeaseDuration);
        Assert.Equal(5, DurableInboxContinuationPump.DefaultMaxFailuresBeforePoison);
        Assert.Equal(TimeSpan.FromSeconds(1), DurableInboxContinuationPump.DefaultInitialFailureBackoff);
        Assert.Equal(TimeSpan.FromMinutes(1), DurableFailureBackoff.Maximum);
    }
}
