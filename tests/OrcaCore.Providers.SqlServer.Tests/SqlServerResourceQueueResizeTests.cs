using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
namespace OrcaCore.Providers.SqlServer.Tests;
[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceQueueResizeTests(SqlServerContainerFixture container)
{
    [Theory]
    [ClassData<DurableResourceGrantRaceCertification.QueueResizeSchedules>]
    public Task ResourceQueueResize_MixedPool(DurableResourceGrantRaceCertification.QueueResizeCase schedule)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DurableResourceGrantRaceCertification.QueueResizeAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), schedule);
    }
}
