using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerResourceConfirmationTests(SqlServerContainerFixture container)
{
    [Theory]
    [ClassData<ResourceConfirmationCertification.Schedules>]
    public Task ResourceConfirmation_Protocol(ResourceConfirmationCertification.Case schedule)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return ResourceConfirmationCertification.RunAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), schedule);
    }
}
