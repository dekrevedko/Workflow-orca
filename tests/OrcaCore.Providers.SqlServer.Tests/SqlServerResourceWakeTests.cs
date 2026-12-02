using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.SqlServer.Tests;
[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceWakeTests(SqlServerContainerFixture container)
{
    [Theory]
    [ClassData<ResourceWakeCertification.Schedules>]
    public Task ResourceWake_Protocol(ResourceWakeCertification.Case schedule)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return ResourceWakeCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), schedule);
    }
}
