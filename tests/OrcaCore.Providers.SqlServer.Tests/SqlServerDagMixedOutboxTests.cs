using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDagMixedOutboxTests(SqlServerContainerFixture container)
{
    [Fact]
    public Task DagFacade_MixedOutboxAndPrivateLineageSurviveProcessRestart() => DagProcessRestartCertification.RunMixedOutboxAsync(
        "sqlserver", container.ConnectionString, SqlServerContainerFixture.CreateSchemaName(), TestContext.Current.CancellationToken);
}
