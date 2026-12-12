using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDagLinearizabilityTests
{
    [Fact]
    public async Task DagConcurrentCancellation_LinearizesRealCalls()
    {
        var token = TestContext.Current.CancellationToken;
        await using var container = new PostgreSqlBuilder("postgres:17-alpine").WithDatabase("orcacore")
            .WithUsername("orcacore").WithPassword("orcacore").Build();
        await container.StartAsync(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var clock = new DagLinearizabilityClock(deadline.Token);
        await using var provider = new PostgreSqlWorkflowStore(container.GetConnectionString(), clock);
        await provider.InitializeAsync(deadline.Token);
        provider.DagTransactionClock.TestUtcNow = clock.GetUtcNow;
        await DagRunCertification.ConcurrentCancellationLinearizesAsync(provider, false, clock.HoldNext, deadline.Token);
        await DagRunCertification.ConcurrentCancellationLinearizesAsync(provider, true, clock.HoldNext, deadline.Token);
    }
}
