using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerTerminalTests(SqlServerContainerFixture database)
{
    [Fact]
    [Trait("AC", "AC-700")]
    public async Task ColdObserverSeesRemoteRejectionAndCompletion()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var options = new SqlServerDurableProviderOptions(database.ConnectionString, SqlServerContainerFixture.CreateSchemaName());
        await DurableTerminalCertification.VerifyAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(options),
            typeof(SqlServerDurableProviderOptions), token);
    }
}
