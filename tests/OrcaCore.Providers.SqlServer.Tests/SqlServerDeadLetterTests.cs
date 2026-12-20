using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerDeadLetterTests(SqlServerContainerFixture database)
{
    private readonly string schema = SqlServerContainerFixture.CreateSchemaName();
    private IServiceCollection Services() => new ServiceCollection()
        .AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema));

    [Fact]
    [Trait("AC", "AC-670")]
    public Task PurgeRace() => DeadLetterRetentionCertification.VerifyAsync(Services, true);

    [Fact]
    [Trait("AC", "AC-665")]
    [Trait("AC", "AC-666")]
    [Trait("AC", "AC-667")]
    [Trait("AC", "AC-669")]
    public Task IndependentDeliveriesAcrossHosts() =>
        DeadLetterCertification.VerifyAsync(Services(), typeof(SqlServerDurableProviderOptions), Services);

    [Fact]
    [Trait("AC", "AC-668")]
    [Trait("AC", "AC-670")]
    public Task Publication() =>
        DeadLetterCertification.PublicationAsync(Services(), typeof(SqlServerDurableProviderOptions));

    [Fact]
    [Trait("AC", "AC-667")]
    [Trait("AC", "AC-669")]
    public async Task AbortRollsBackPoisonAndCommandIncludingReceiptAndAudit()
    {
        var token = TestContext.Current.CancellationToken;
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var first = Services().AddSingleton<IDeadLetterAuthorization, Operator>().BuildServiceProvider();
        var inbox = first.GetRequiredService<IWorkflowInboxStore>();
        var admin = first.GetRequiredService<IWorkflowDeadLetterStore>();
        var envelope = new DurableEventEnvelope
        {
            EventId = EventId.Create("receipt-1"), EventName = "receipt",
            CorrelationId = CorrelationId.Create("order-17"), OccurredAt = DateTimeOffset.UtcNow,
            Route = new() { Kind = InboxRouteKinds.Correlation, DefinitionId = DefinitionId.New() }
        };
        var acceptance = new InboxAcceptance(envelope, "fingerprint", envelope.OccurredAt);
        Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, (await inbox.AcceptAsync(acceptance, token)).Disposition);

        async Task AbortNext(Func<Task> operation)
        {
            await using var command = new SqlCommand($"""
                create trigger [{schema}].[abort_recovery] on [{schema}].[orcacore_provider_state] after update as
                begin
                    throw 51001, 'Synthetic recovery rollback.', 1;
                end;
                """, connection);
            await command.ExecuteNonQueryAsync(token);
            try
            {
                var failure = await Assert.ThrowsAsync<SqlException>(operation);
                Assert.Equal(51001, failure.Number);
            }
            finally
            {
                command.CommandText = $"drop trigger [{schema}].[abort_recovery]";
                await command.ExecuteNonQueryAsync(token);
            }
        }

        async Task<string> Snapshot()
        {
            await using var command = new SqlCommand(
                $"select payload_json from [{schema}].[orcacore_provider_state] where state_key='workflow'", connection);
            return Assert.IsType<string>(await command.ExecuteScalarAsync(token));
        }

        Task Poison() => inbox.MarkPoisonedAsync(envelope.EventId, InboxRecordState.Received, "bad-format", "private", token);
        var original = await Snapshot();
        await AbortNext(Poison);
        Assert.Equal(original, await Snapshot());
        await Poison();
        var episode = Assert.Single((await admin.QueryAsync(new(), token)).Items);
        Assert.True(episode.ClosureOnly);
        Assert.Null(episode.Detail);
        Assert.Equal("private", (await admin.GetAsync(episode.Id, true, token))!.Detail);
        var resolve = new DeadLetterCommand(Guid.NewGuid(), episode.Store, episode.Id,
            episode.DeliveryId, episode.Generation, episode.Revision, "source corrected");
        var poisoned = await Snapshot();
        await AbortNext(() => admin.ResolveAsync(resolve, token));
        Assert.Equal(poisoned, await Snapshot());
        var result = await admin.ResolveAsync(resolve, token);
        Assert.Equal(DeadLetterOutcome.Resolved, result.Outcome);

        await using var cold = Services().AddSingleton<IDeadLetterAuthorization, Operator>().BuildServiceProvider();
        var replay = cold.GetRequiredService<IWorkflowDeadLetterStore>();
        Assert.Equal(result, await replay.ResolveAsync(resolve, token));
        Assert.Equal(DeadLetterStatus.Resolved, (await replay.GetAsync(episode.Id, token: token))!.Status);
        Assert.Equal(InboxAcceptanceCommitDisposition.Duplicate,
            (await cold.GetRequiredService<IWorkflowInboxStore>().AcceptAsync(acceptance, token)).Disposition);
        await using var denied = Services().BuildServiceProvider();
        var unauthorized = denied.GetRequiredService<IWorkflowDeadLetterStore>();
        Assert.Equal(DeadLetterOutcome.Denied, (await unauthorized.ResolveAsync(resolve, token)).Outcome);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => unauthorized.GetAsync(episode.Id, token: token));

        using var persisted = System.Text.Json.JsonDocument.Parse(await Snapshot());
        var recovery = persisted.RootElement.GetProperty("recovery");
        Assert.Single(recovery.GetProperty("receipts").EnumerateObject());
        var audit = recovery.GetProperty("audit").EnumerateArray().ToArray();
        Assert.Single(audit, row => row.GetProperty("operation").GetString() == "poison");
        Assert.Single(audit, row => row.GetProperty("outcome").GetString() == "Resolved");
        Assert.Single(audit, row => row.GetProperty("outcome").GetString() == "replay-Resolved");
        Assert.Equal(2, audit.Count(row => row.GetProperty("outcome").GetString() == "Denied"));
    }

    [Fact]
    [Trait("AC", "AC-670")]
    public async Task MissingRecoveryConstraint_PreventsColdStartupEvenWhenJournalDigestMatches()
    {
        var token = TestContext.Current.CancellationToken;
        var documents = await database.CreateDocumentsAsync(schema);
        await documents.InitializeAsync(token);
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand(
            $"alter table [{schema}].orcacore_provider_state drop constraint ck_orcacore_recovery_v1", connection);
        await command.ExecuteNonQueryAsync(token);
        var cold = new SqlServerStateDocumentStore(database.ConnectionString, schema);
        var error = await Assert.ThrowsAsync<SqlException>(() => cold.InitializeAsync(token));
        Assert.Equal(51000, error.Number);
    }

    private sealed class Operator : IDeadLetterAuthorization
    {
        public ValueTask<DeadLetterAccess?> AuthorizeAsync(Guid store, DeadLetterPermission permission,
            Guid? episodeId, CancellationToken token) => ValueTask.FromResult<DeadLetterAccess?>(
                new(store, "sql-test-operator", permission));
    }
}
