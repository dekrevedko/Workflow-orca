using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
[Trait("AC", "AC-648")]
public sealed class PostgreSqlWriterAuditTests
{
    [Fact]
    public async Task PostgreSqlWriterAudit()
    {
        var token = TestContext.Current.CancellationToken;
        await using var database = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await database.StartAsync(token);
        await using var store = new PostgreSqlWorkflowStore(database.GetConnectionString());
        await store.InitializeAsync(token);
        await ProviderWriterAuditTests.VerifyAsync(store, token, globalWaitIds: true);
    }
}
