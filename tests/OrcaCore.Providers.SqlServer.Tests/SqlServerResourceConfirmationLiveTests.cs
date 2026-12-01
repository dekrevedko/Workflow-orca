using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceConfirmationLiveTests(SqlServerContainerFixture container)
{
    [Fact]
    public Task ResourceConfirmation_LiveQuarantineMismatch()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return ResourceConfirmationLiveCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions));
    }
}
