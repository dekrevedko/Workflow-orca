using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerCreationTimeTests(SqlServerContainerFixture container)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RawProjection_RetainsCreationAcrossColdLifecycle(bool legacy)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return DurableCreationTimeCertification.ColdLifecycleAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            legacy, TestContext.Current.CancellationToken);
    }
}
