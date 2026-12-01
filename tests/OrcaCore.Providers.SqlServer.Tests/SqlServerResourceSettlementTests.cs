using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.SqlServer.Tests;
[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceSettlementTests(SqlServerContainerFixture container)
{
    [Theory]
    [ClassData<ResourceSettlementCertification.Schedules>]
    public Task ResourceSettlement_Protocol(ResourceSettlementCertification.Case schedule)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return ResourceSettlementCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)), typeof(SqlServerDurableProviderOptions), schedule);
    }
}
