using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerConfirmationOwnershipTests(SqlServerContainerFixture container)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConfirmationOwnership_RepairSurvivesCallerLoss(bool cancelAfterAcceptance)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        return ResourceSettlementCertification.ConfirmWhileOwnedAsync(() => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(container.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), cancelAfterAcceptance);
    }
}
