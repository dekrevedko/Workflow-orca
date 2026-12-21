using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlLanePolicyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-691")]
    public async Task HostedRequestsAndExpiry(bool grouped)
    {
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(TestContext.Current.CancellationToken);
        await HostedLanePolicyCertification.VerifyAsync(s =>
            s.AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")), grouped);
    }
}
