using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagFanOutTests(SqlServerContainerFixture container)
{
    [Fact]
    public Task DagScheduler_DoesNotLookAheadAcrossLargeFanOut() =>
        DagRunCertification.NoLookAheadAcrossLargeFanOutAsync(
            new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(
                new(container.ConnectionString, SqlServerContainerFixture.CreateSchemaName())),
            TestContext.Current.CancellationToken);
}
