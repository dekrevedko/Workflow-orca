using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagDiamondTests(SqlServerContainerFixture container)
{
    [Fact]
    public Task DagFacade_TypedDiamondAndParkedAdmissionSurviveProcessRestart() => DagProcessRestartCertification.RunDiamondAsync(
        "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(), TestContext.Current.CancellationToken);
}
