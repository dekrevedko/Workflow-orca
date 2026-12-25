using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlTerminalTests
{
    [Fact]
    [Trait("AC", "AC-700")]
    public async Task ColdObserverSeesRemoteRejectionAndCompletion()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        var options = new PostgreSqlDurableProviderOptions(database.GetConnectionString(), "public");
        await DurableTerminalCertification.VerifyAsync(
            () => new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(options),
            typeof(PostgreSqlDurableProviderOptions), token);
    }
}
