using System.Data;
using System.Text.Json;
using OrcaCore.Abstractions.Providers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerWorkerSelectionTests(SqlServerContainerFixture database, ITestOutputHelper output)
{
    private readonly string schema = SqlServerContainerFixture.CreateSchemaName();

    private ServiceProvider Build() => new ServiceCollection()
        .AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)).BuildServiceProvider();

    [Fact]
    public async Task UnsupportedPrefixAndTimedOutClaimLeaveOriginalAttemptsIntact()
    {
        var token = TestContext.Current.CancellationToken;
        await using var first = Build();
        await using var second = Build();
        await WorkerSelectionSqlServerCertification.AssertSkewAsync(first, second, async run =>
        {
            await using var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync(token);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await SqlServerSchema.AcquireTransactionLockAsync(connection, transaction,
                "orcacore:state:" + schema + ":workflow", token);
            try { await run(); }
            finally { await transaction.RollbackAsync(token); }
        }, output.WriteLine, token);
    }

    [Fact]
    public async Task ContinuationsRequireExactReadersAndRecoveryPreservesControlWork()
    {
        await using var first = Build();
        await using var second = Build();
        await WorkerSelectionCertification.VerifySelectionAsync(first, second, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RecoveryFiltersForeignDeadlineAndControlBeforeTakingOne()
    {
        await using var first = Build();
        await WorkerSelectionSqlServerCertification.AssertPartitionedRecoveryAsync(first, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task MissingActivationIsRepairedWithoutTakingTheContinuation()
    {
        await using var first = Build();
        await WorkerSelectionCertification.VerifyRepairAsync(first, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BatchOneSkipsUnsupportedPrefixInAllLanesAcrossIndependentRoots()
    {
        const int prefix = 4096;
        var token = TestContext.Current.CancellationToken;
        var definition = Guid.CreateVersion7();
        await using var first = Build();
        await using var second = Build();
        var documents = await database.CreateDocumentsAsync(schema);
        await WorkerSelectionCertification.VerifySkewAsync(first, second, definition, prefix,
            Seed, CheckUnsupported, output.WriteLine, token);

        async Task Seed()
        {
            // Populate through the provider state machine, then bulk-load this
            // synthetic population so setup costs one document write.
            var engine = new SqlServerWorkflowStateEngine { ClaimTime = DateTimeOffset.UtcNow };
            using var rows = new DataTable();
            rows.Columns.Add("instance_id", typeof(Guid));
            rows.Columns.Add("recover_at", typeof(DateTimeOffset));
            rows.Columns.Add("payload", typeof(string));
            var due = DateTimeOffset.UtcNow.AddHours(-1);
            foreach (var (batch, start, payload) in WorkerSelectionSqlServerCertification.Population(first, definition, prefix, due))
            {
                rows.Rows.Add(batch.StreamId.InstanceId.Value, due, payload);
                Assert.True((await engine.AppendAsync(batch, token)).IsSuccess);
                var result = await engine.AcceptStartOrDeliverAsync(start, token);
                Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, result.Disposition);
                await engine.RecordHandoffFailureAsync(start.Acceptance.Envelope.EventId, InboxRecordState.Received,
                    0, 3, due, "transient", null, token);
            }
            using var bulk = new SqlBulkCopy(database.ConnectionString)
                { DestinationTableName = $"[{schema}].[orcacore_instance_authority]" };
            await bulk.WriteToServerAsync(rows, token);
            await documents.ExecuteAsync(SqlServerStateDocumentStore.WorkflowStateKey,
                _ => engine, _ => Task.FromResult(true),
                state => JsonSerializer.Serialize(state.Capture(), SqlServerStateDocumentStore.JsonOptions), token);
        }

        async Task CheckUnsupported()
        {
            var payload = await documents.ReadPayloadAsync(SqlServerStateDocumentStore.WorkflowStateKey, token);
            var snapshot = SqlServerWorkflowStore.ReadSnapshot(payload!);
            Assert.Equal(prefix * 2, snapshot.Outbox.Count(row => row.Write.DispatchAttempt == 0 &&
                row.ClaimedUntil is null && row.State == OutboxRecordState.Pending));
            Assert.Equal(prefix, snapshot.Inbox.Count(row => row.Envelope?.Route.DefinitionVersion?.Value == 2 &&
                row.State == InboxRecordState.Received && row.HandoffFailureCount == 1 && row.PoisonCode is null));
            Assert.Equal(prefix, snapshot.StartIntents.Count(intent => intent.DefinitionVersion.Value == 2 &&
                intent.State == InboxStartIntentState.Pending));
        }
    }
}
