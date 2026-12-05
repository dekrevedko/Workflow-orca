using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagReadyCrashTests(SqlServerContainerFixture container)
{
    [Theory]
    [InlineData("ready-before-ack")]
    [InlineData("ready-after-ack")]
    [InlineData("ready-poisoned")]
    [InlineData("ready-while-mapper")]
    public Task DagReadyHint_DiscoveryRecoversAfterProcessDeath(string cut) =>
        DagProcessRestartCertification.RunReadyCrashAsync(
            "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(),
            cut, TestContext.Current.CancellationToken);
}
