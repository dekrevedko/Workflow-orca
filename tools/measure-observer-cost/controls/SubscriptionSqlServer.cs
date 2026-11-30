using Microsoft.Data.SqlClient;
using OrcaCore.ProviderCertification;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

public sealed partial class SqlServerProviderCertificationTests
{
    [Fact]
    public async Task DagObserverCost_ExpiryOnlyRenewalAndUnsubscribe()
    {
        var now = DagRunCertification.WakeTestTime();
        var store = certificationStore!;
        store.DagTransactionClock.TestUtcNow = () => now;
        var subscriptions = "[" + certificationDocuments!.Schema.Replace("]", "]]", StringComparison.Ordinal) +
            "].[dag_run_subscriptions]";
        await using var monitor = new SqlConnection(container.ConnectionString);
        await DagRunCertification.VerifySubscriptionExpiryOnlyAsync(store, monitor, subscriptions,
            now, by => now += by, TestContext.Current.CancellationToken);
    }
}
