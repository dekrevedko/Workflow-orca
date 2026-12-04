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

    [Fact]
    public Task DagFacade_SeparatesResourceBudgetFromNodeAdmissionAcrossRestart() => DagProcessRestartCertification.RunResourceBudgetAsync(
        "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(), TestContext.Current.CancellationToken);

    [Fact]
    public Task Companion_QuarantineIsDiscoverableAfterWorkerDiesBeforeJobLabelling() => DagProcessRestartCertification.RunUnlabelledJobAsync(
        "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DagFacade_CrashHandoffSurvivesProcessTermination(bool successfulOutputCommitted) => DagProcessRestartCertification.RunCrashHandoffAsync(
        "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(), successfulOutputCommitted, TestContext.Current.CancellationToken);
}
