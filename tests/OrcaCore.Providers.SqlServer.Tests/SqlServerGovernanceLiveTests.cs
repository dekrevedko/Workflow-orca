using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.SqlServer.Tests;
[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerGovernanceLiveTests(SqlServerContainerFixture container)
{
    [Theory]
    [Trait("AC", "AC-650")]
    [ClassData<DurableResourceGrantRaceCertification.LiveSchedules>]
    public Task Governance_LiveOwnership(DurableResourceGrantRaceCertification.LiveCase scenario)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DurableResourceGrantRaceCertification.LiveOwnershipAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), scenario);
    }
}
