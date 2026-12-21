using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerLanePolicyTests(SqlServerContainerFixture database)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-691")]
    public async Task HostedRequestsAndExpiry(bool grouped)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        await HostedLanePolicyCertification.VerifyAsync(s =>
            s.AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)), grouped);
    }
}
