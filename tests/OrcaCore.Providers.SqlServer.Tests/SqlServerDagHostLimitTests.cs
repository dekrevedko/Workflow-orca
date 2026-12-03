using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagHostLimitTests(SqlServerContainerFixture container)
{
    [Fact]
    public Task DagScheduler_RespectsReplacementLimitWithoutReleasingParkedSlots()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DagRunCertification.LowerHostLimitPreservesExistingSlotsAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            TestContext.Current.CancellationToken);
    }
}
