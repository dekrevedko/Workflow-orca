using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagMixedOutboxTests(SqlServerContainerFixture container)
{
    [Theory]
    [InlineData("handoff-before-intent")]
    [InlineData("handoff-after-intent")]
    [InlineData("handoff-before-join")]
    [InlineData("handoff-after-join")]
    [InlineData("handoff-after-join-ack")]
    public Task DagFacade_HealthyChildHandoffSurvivesProcessDeath(string cut) => DagProcessRestartCertification.RunHealthyHandoffAsync(
        "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(), cut, TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFacade_AddressedObserverSurvivesProcessDeath() => DagProcessRestartCertification.RunAddressedObserverCrashAsync(
        "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(), TestContext.Current.CancellationToken);

    [Fact]
    public Task DagFacade_MixedOutboxAndPrivateLineageSurviveProcessRestart() => DagProcessRestartCertification.RunMixedOutboxAsync(
        "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(), TestContext.Current.CancellationToken);
}
