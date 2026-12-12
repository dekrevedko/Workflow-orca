using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryDagLinearizabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DagConcurrentCancellation_LinearizesRealCalls(bool reverse)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var clock = new DagLinearizabilityClock(deadline.Token);
        using var provider = InMemoryProviderPorts.Create(clock);
        await DagRunCertification.ConcurrentCancellationLinearizesAsync(provider.EventStore, reverse, clock.HoldNext,
            deadline.Token);
    }
}
