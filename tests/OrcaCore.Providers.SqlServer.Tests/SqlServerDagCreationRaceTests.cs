using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagCreationRaceTests(SqlServerContainerFixture container)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task DagFacade_CompetingCreates(bool differentInput, bool secondWins)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DagRunCertification.ConcurrentCreationAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            differentInput, secondWins, TestContext.Current.CancellationToken);
    }
}
