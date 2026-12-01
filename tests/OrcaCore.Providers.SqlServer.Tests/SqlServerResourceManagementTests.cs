using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceManagementTests(SqlServerContainerFixture container)
{
    [Theory]
    [ClassData<ResourceManagementCertification.Schedules>]
    public Task ResourceManagement_Protocol(ResourceManagementCertification.Case schedule)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return ResourceManagementCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), schedule);
    }
}
