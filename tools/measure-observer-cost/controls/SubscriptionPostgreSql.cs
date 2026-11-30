using Npgsql;
using OrcaCore.ProviderCertification;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

public sealed partial class PostgreSqlProviderCertificationTests
{
    [Fact]
    public async Task DagObserverCost_ExpiryOnlyRenewalAndUnsubscribe()
    {
        var now = DagRunCertification.WakeTestTime();
        var store = certificationStore!;
        store.DagTransactionClock.TestUtcNow = () => now;
        await using var monitor = new NpgsqlConnection(container.GetConnectionString());
        await DagRunCertification.VerifySubscriptionExpiryOnlyAsync(store, monitor, "dag_run_subscriptions",
            now, by => now += by, TestContext.Current.CancellationToken);
    }
}
