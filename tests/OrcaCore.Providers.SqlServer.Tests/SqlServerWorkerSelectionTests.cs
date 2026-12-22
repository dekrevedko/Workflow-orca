using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using OrcaCore.Abstractions.Ids;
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
    [Trait("AC", "AC-684")]
    public async Task IndependentWorkersClaimBoundedContinuationGroups()
    {
        await using var first = Build();
        await using var second = Build();
        await GroupedContinuationCertification.VerifyAsync(first, second, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-684")]
    public async Task RestartFiltersRetainedTargetsAndRespectsLiveStream(bool grouped)
    {
        const string execution = "invoice/v1";
        var token = TestContext.Current.CancellationToken;
        var documents = await database.CreateDocumentsAsync(schema);
        var a = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var b = InstanceId.Parse(Guid.CreateVersion7().ToString());
        static OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var rows = Enumerable.Range(0, 6).Select(_ => Wake()).ToArray();
        var other = Wake();
        await using (var seed = Build())
        {
            var events = seed.GetRequiredService<IWorkflowEventStore>();
            Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(a, execution, rows), token)).IsSuccess);
            Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(b, execution, other), token)).IsSuccess);
        }

        // Inject retained coordinates that current append validation would refuse.
        var key = SqlServerStateDocumentStore.WorkflowStateKey;
        await documents.ExecuteAsync(key, payload => JsonNode.Parse(payload!)!, state =>
        {
            var outbox = state["outbox"]!.AsArray();
            outbox[0]!["write"]!["workerInstanceId"] = b.Value;
            outbox[1]!["write"]!["retryNotBefore"] = DateTimeOffset.UtcNow.AddDays(1);
            outbox[2]!["write"]!["destination"] = "other";
            return Task.FromResult(true);
        }, state => state.ToJsonString(), token);

        await using (var first = Build())
        {
            var store = first.GetRequiredService<IWorkflowOutboxStore>();
            var request = grouped
                ? GroupedContinuationProbe.Request(first, execution, 1, 1, 2, 2)
                : GroupedContinuationProbe.Request(first, execution, 1, 0, 1, 1, grouped: false);
            var claimed = await store.ClaimAsync(request, token);
            Assert.Equal(rows.Skip(3).Take(grouped ? 2 : 1).Select(row => row.OutboxRecordId),
                claimed.Select(row => row.OutboxRecordId));
        }

        // Model a pre-upgrade worker that already owns a mismatched A -> B claim.
        // The surviving leases must still block A's remaining sibling and leave B free.
        await documents.ExecuteAsync(key, payload => JsonNode.Parse(payload!)!, state =>
        {
            foreach (var row in state["outbox"]!.AsArray().Skip(3).Take(grouped ? 2 : 1))
                row!["write"]!["workerInstanceId"] = b.Value;
            return Task.FromResult(true);
        }, state => state.ToJsonString(), token);
        await using var restarted = Build();
        var peer = restarted.GetRequiredService<IWorkflowOutboxStore>();
        var opposite = GroupedContinuationProbe.Request(restarted, execution, 1, 1, 2, 2, !grouped);
        Assert.Equal(other.OutboxRecordId, Assert.Single(await peer.ClaimAsync(opposite, token)).OutboxRecordId);
        Assert.Empty(await peer.ClaimAsync(opposite, token));
        await GroupedContinuationProbe.AssertMismatchAsync(restarted, execution, token);
        var payload = await documents.ReadPayloadAsync(key, token);
        Assert.DoesNotContain("claimedStreamId", payload);
        Assert.All(SqlServerWorkflowStore.ReadSnapshot(payload!).Outbox.Take(3), row =>
        {
            Assert.Equal(OutboxRecordState.Pending, row.State);
            Assert.Equal(0, row.Write.DispatchAttempt);
            Assert.Null(row.ClaimedUntil);
        });
    }

    [Fact]
    [Trait("AC", "AC-684")]
    public async Task OverflowInExtraMemberLeavesEntireDocumentUnchanged()
    {
        const string execution = "orders/v1";
        var token = TestContext.Current.CancellationToken;
        await using var root = Build();
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var batch = GroupedContinuationProbe.Batch(id, execution,
            new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]),
            new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [2]));
        Assert.True((await root.GetRequiredService<IWorkflowEventStore>().AppendAsync(batch, token)).IsSuccess);
        var documents = await database.CreateDocumentsAsync(schema);
        var key = SqlServerStateDocumentStore.WorkflowStateKey;
        await documents.ExecuteAsync(key, payload => JsonNode.Parse(payload!)!, state =>
        {
            state["outbox"]![1]!["write"]!["dispatchAttempt"] = int.MaxValue;
            return Task.FromResult(true);
        }, state => state.ToJsonString(), token);

        var before = await documents.ReadPayloadAsync(key, token);
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var request = GroupedContinuationProbe.Request(root, execution, 1, 1, 2, 2);
        await Assert.ThrowsAsync<OverflowException>(() => store.ClaimAsync(request, token));
        Assert.Equal(before, await documents.ReadPayloadAsync(key, token));
    }

    [Fact]
    [Trait("AC", "AC-684")]
    public async Task GroupedClaimsSkipLockedAuthorityWithoutAdvancingItsTurn()
    {
        const string execution = "orders/v1";
        var token = TestContext.Current.CancellationToken;
        await using var root = Build();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var request = GroupedContinuationProbe.Request(root, execution, 1, 1, 2, 2);
        var first = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var second = InstanceId.Parse(Guid.CreateVersion7().ToString());
        static OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var a = GroupedContinuationProbe.Batch(first, execution, Wake(), Wake());
        var b = GroupedContinuationProbe.Batch(second, execution, Wake(), Wake());
        Assert.True((await events.AppendAsync(a, token)).IsSuccess);
        Assert.True((await events.AppendAsync(b, token)).IsSuccess);

        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select instance_id from [{schema}].[orcacore_instance_authority] " +
            "with (xlock, rowlock) where instance_id = @id";
        command.Parameters.Add(new SqlParameter("@id", first.Value));
        Assert.Equal(first.Value, await command.ExecuteScalarAsync(token));
        var selected = await store.ClaimAsync(request, token);
        Assert.Equal(b.OutboxRecords.Select(row => row.OutboxRecordId), selected.Select(row => row.OutboxRecordId));
        foreach (var row in selected)
            Assert.True(await store.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, token));
        await transaction.RollbackAsync(token);
        var next = await store.ClaimAsync(request, token);
        Assert.Equal(a.OutboxRecords.Select(row => row.OutboxRecordId), next.Select(row => row.OutboxRecordId));
        Assert.All(next, row => Assert.Equal(1, row.DispatchAttempt));
    }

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
