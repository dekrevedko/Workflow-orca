using System.Text.Json;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.SqlServer.Internal;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerTypedSubscriptionTests(SqlServerContainerFixture database)
{
    [Fact]
    [Trait("AC", "AC-661")]
    public async Task FullTargetAndFanoutAreAtomicAcrossConnections()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var documents = await database.CreateDocumentsAsync(schema);
        var engine = new SqlServerWorkflowStateEngine { ClaimTime = DateTimeOffset.UtcNow };
        var token = TestContext.Current.CancellationToken;
        ServiceProvider Open() => new ServiceCollection()
            .AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)).BuildServiceProvider();
        await using var first = Open();
        await using var second = Open();
        await PostgreSqlSubscriptionCertification.LimitsAsync(first.GetRequiredService<IWorkflowEventStore>(),
            second.GetRequiredService<IWorkflowInboxStore>(), TestContext.Current.TestOutputHelper!.WriteLine, token,
            engine, async batch => Assert.True((await engine.AppendAsync(batch, token)).IsSuccess),
            () => documents.ExecuteAsync(SqlServerStateDocumentStore.WorkflowStateKey,
                _ => engine, _ => Task.FromResult(true),
                state => JsonSerializer.Serialize(state.Capture(), SqlServerStateDocumentStore.JsonOptions), token));
    }

    [Fact]
    [Trait("AC", "AC-660")]
    public async Task FourParkedObserversAndOneEarlyReply()
    {
        await TypedSubscriptionCertification.VerifyAsync(new ServiceCollection()
            .AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, SqlServerContainerFixture.CreateSchemaName())),
            typeof(SqlServerDurableProviderOptions));
    }
}
