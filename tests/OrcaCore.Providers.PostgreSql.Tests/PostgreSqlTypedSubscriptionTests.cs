using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;
using Testcontainers.PostgreSql;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlTypedSubscriptionTests
{
    [Fact]
    [Trait("AC", "AC-660")]
    public async Task FourParkedObserversAndOneEarlyReply()
    {
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(TestContext.Current.CancellationToken);
        await TypedSubscriptionCertification.VerifyAsync(new ServiceCollection()
            .AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public")),
            typeof(PostgreSqlDurableProviderOptions));
    }
}
