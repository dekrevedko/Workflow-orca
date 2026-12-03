using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerCompanionReplayTests(SqlServerContainerFixture container)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task CompanionReplay_AdoptsJobAndConsumesStableWatcherReport(bool early)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return CompanionReplayCertification.RunAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), early);
    }
}
