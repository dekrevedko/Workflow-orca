using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagAuthoredOrderTests(SqlServerContainerFixture container)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DagScheduler_AdmitsSimultaneousReadyRootsInAuthoredOrder(bool secondHost)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DagRunCertification.AuthoredReadyOrderAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            secondHost, TestContext.Current.CancellationToken);
    }

    [Fact]
    public Task DagScheduler_DiscardsHigherMappingWhenLowerOrdinalBecomesReady() =>
        DagRunCertification.LowerReadyInvalidatesHigherMappingAsync(
            new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(
                new(container.ConnectionString, SqlServerContainerFixture.CreateSchemaName())),
            TestContext.Current.CancellationToken);
}
