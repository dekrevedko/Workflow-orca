using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagLinearizabilityTests(SqlServerContainerFixture container)
{
    [Fact]
    public async Task DagConcurrentCancellation_LinearizesRealCalls()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var clock = new DagLinearizabilityClock(deadline.Token);
        var provider = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(), clock);
        provider.DagTransactionClock.TestUtcNow = clock.GetUtcNow;
        await DagRunCertification.ConcurrentCancellationLinearizesAsync(provider, false, clock.HoldNext, deadline.Token);
        await DagRunCertification.ConcurrentCancellationLinearizesAsync(provider, true, clock.HoldNext, deadline.Token);
    }
}
