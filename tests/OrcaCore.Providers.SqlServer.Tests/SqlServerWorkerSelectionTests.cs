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
    [Trait("AC", "AC-698")]
    public async Task EmptyPollAfterFirstSettlementDoesNotProveThatTheStreamIsDrained()
    {
        const string execution = "orders/v1";
        var token = TestContext.Current.CancellationToken;
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        static OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var batch = GroupedContinuationProbe.Batch(id, execution, Wake(), Wake());
        var hidden = batch.OutboxRecords[1].OutboxRecordId;
        int attempt;
        await using (var root = Build())
        {
            var events = root.GetRequiredService<IWorkflowEventStore>();
            Assert.True((await events.AppendAsync(batch, token)).IsSuccess);
            var store = root.GetRequiredService<IWorkflowOutboxStore>();
            var request = GroupedContinuationProbe.Request(root, execution, 1, 0, 1, 1);
            var first = Assert.Single(await store.ClaimAsync(request, token));
            Assert.Equal(batch.OutboxRecords[0].OutboxRecordId, first.OutboxRecordId);
            Assert.True(await store.MarkAsync(first.OutboxRecordId, first.DispatchAttempt, OutboxRecordState.Dispatched, token));

            // All observed records have settled. One empty read can still hide
            // another committed continuation on this same stream.
            await using var connection = new SqlConnection(database.ConnectionString);
            await connection.OpenAsync(token);
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await using var hold = new SqlCommand(
                $"select payload from [{schema}].[orcacore_instance_authority] " +
                "with (xlock, rowlock, forceseek) where instance_id = @id", connection, tx);
            hold.Parameters.AddWithValue("@id", id.Value);
            Assert.NotNull(await hold.ExecuteScalarAsync(token));
            Assert.Empty(await store.ClaimAsync(request, token));
            await tx.RollbackAsync(token);

            var late = Assert.Single(await store.ClaimAsync(request, token));
            Assert.Equal(hidden, late.OutboxRecordId);
            attempt = late.DispatchAttempt;
            Assert.Equal(1, attempt);
            // Model the release a stopping host performs before admission.
            Assert.True(await store.ReleaseAsync(hidden, attempt, token));
        }

        await using var successor = Build();
        var recovered = successor.GetRequiredService<IWorkflowOutboxStore>();
        Assert.Equal(OutboxRecordState.Retryable, (await recovered.GetStateAsync(hidden, token)).Value);
        var poll = GroupedContinuationProbe.Request(successor, execution, 1, 0, 1, 1);
        var retry = Assert.Single(await recovered.ClaimAsync(poll, token));
        Assert.Equal(hidden, retry.OutboxRecordId);
        Assert.Equal(attempt + 1, retry.DispatchAttempt);
        Assert.False(await recovered.MarkAsync(hidden, attempt, OutboxRecordState.Dispatched, token));
        Assert.True(await recovered.MarkAsync(hidden, retry.DispatchAttempt, OutboxRecordState.Dispatched, token));
        Assert.Empty(await recovered.ClaimAsync(poll, token));
        Assert.Equal(OutboxRecordState.Dispatched, (await recovered.GetStateAsync(hidden, token)).Value);
    }

    [Fact]
    public async Task ConcurrentBatchesKeepEachIssuedTurnAndPreserveSiblingOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var documents = await database.CreateDocumentsAsync(schema);
        await using var host = Build();
        var store = host.GetRequiredService<IWorkflowEventStore>();
        var batches = Enumerable.Range(0, 24).Select(index =>
        {
            var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
            var writes = Enumerable.Range(0, 1 + index % 8)
                .Select(_ => new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1])).ToArray();
            return GroupedContinuationProbe.Batch(id, "plan", writes);
        }).ToArray();
        await Task.WhenAll(batches.Select(async batch => Assert.True((await store.AppendAsync(batch, token)).IsSuccess)));
        foreach (var size in new[] { 256, 257 })
        {
            var batch = GroupedContinuationProbe.Batch(InstanceId.Parse(Guid.CreateVersion7().ToString()), "plan",
                Enumerable.Range(0, size).Select(_ => new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1])).ToArray());
            Assert.True((await store.AppendAsync(batch, token)).IsSuccess);
            batches = [.. batches, batch];
        }
        var snapshot = await SqlServerTestRecords.ReadAsync(documents, token);
        var turns = snapshot.Outbox.ToDictionary(row => row.Write.OutboxRecordId, row => row.WorkerTurn);
        Assert.Equal(batches.Sum(b => b.OutboxRecords.Count), turns.Count);
        Assert.Equal(turns.Count, turns.Values.Distinct().Count());
        foreach (var batch in batches)
        {
            var issued = batch.OutboxRecords.Select(write => turns[write.OutboxRecordId]).ToArray();
            Assert.True(issued[0] > 0);
            Assert.Equal(issued.Order(), issued);
        }
    }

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
        await SqlServerTestRecords.ChangeWorkAsync(documents, """
            worker_instance=case when rn=1 then @other else worker_instance end,
            due_at=case when rn=2 then @later else due_at end,
            destination=case when rn=3 then N'other' else destination end,
            payload_json=case rn
                when 1 then json_modify(payload_json,'$.write.workerInstanceId',convert(nvarchar(36),@other))
                when 2 then json_modify(payload_json,'$.write.retryNotBefore',convert(nvarchar(50),@later,127))
                when 3 then json_modify(payload_json,'$.write.destination',N'other') end
            where rn<=3
            """, b.Value, token);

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
        await SqlServerTestRecords.ChangeWorkAsync(documents, $"""
            worker_instance=@other,
            payload_json=json_modify(payload_json,'$.write.workerInstanceId',convert(nvarchar(36),@other))
            where rn between 4 and {(grouped ? 5 : 4)}
            """, b.Value, token);
        await using var restarted = Build();
        var peer = restarted.GetRequiredService<IWorkflowOutboxStore>();
        var opposite = GroupedContinuationProbe.Request(restarted, execution, 1, 1, 2, 2, !grouped);
        Assert.Equal(other.OutboxRecordId, Assert.Single(await peer.ClaimAsync(opposite, token)).OutboxRecordId);
        Assert.Empty(await peer.ClaimAsync(opposite, token));
        await GroupedContinuationProbe.AssertMismatchAsync(restarted, execution, token);
        var payload = await SqlServerTestRecords.FrameAsync(documents, token);
        Assert.DoesNotContain("claimedStreamId", payload);
        Assert.All((await SqlServerTestRecords.ReadAsync(documents, token)).Outbox.Take(3), row =>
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
        await SqlServerTestRecords.ChangeWorkAsync(documents, """
            attempt=2147483647, payload_json=json_modify(payload_json,'$.write.dispatchAttempt',2147483647) where rn=2
            """, Guid.Empty, token);
        var before = await SqlServerTestRecords.FrameAsync(documents, token);
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var request = GroupedContinuationProbe.Request(root, execution, 1, 1, 2, 2);
        await Assert.ThrowsAsync<OverflowException>(() => store.ClaimAsync(request, token));
        Assert.Equal(before, await SqlServerTestRecords.FrameAsync(documents, token));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LockedContinuationMemberDefersEntireStream(bool head, bool update)
    {
        const string execution = "orders/v1";
        var token = TestContext.Current.CancellationToken;
        await using var root = Build();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var request = GroupedContinuationProbe.Request(root, execution, 1, 0, 1, 1);
        static OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var a = GroupedContinuationProbe.Batch(InstanceId.Parse(Guid.NewGuid().ToString()), execution, Wake(), Wake());
        var b = GroupedContinuationProbe.Batch(InstanceId.Parse(Guid.NewGuid().ToString()), execution, Wake());
        Assert.True((await events.AppendAsync(a, token)).IsSuccess);
        Assert.True((await events.AppendAsync(b, token)).IsSuccess);

        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var table = $"[{schema}].orcacore_workflow_records";
        command.CommandText = (update
            ? $"select payload_json from {table} with (updlock,rowlock,forceseek)"
            : $"update {table} with(rowlock) set state=3,payload_json=json_modify(payload_json,'$.state',3)") +
            " where family='outbox' and key_digest=hashbytes('SHA2_256',@key)";
        command.Parameters.AddWithValue("@key", a.OutboxRecords[head ? 0 : 1].OutboxRecordId.Value.ToString("D"));
        if (update) Assert.IsType<string>(await command.ExecuteScalarAsync(token));
        else Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        Assert.Equal(b.OutboxRecords[0].OutboxRecordId, Assert.Single(await store.ClaimAsync(request, token)).OutboxRecordId);
        await transaction.RollbackAsync(token);
        Assert.Equal(a.OutboxRecords[0].OutboxRecordId, Assert.Single(await store.ClaimAsync(request, token)).OutboxRecordId);
    }

    [Fact]
    public async Task GroupExtrasIgnoreInterleavedUntaggedSibling()
    {
        const string execution = "orders/v1";
        var token = TestContext.Current.CancellationToken;
        await using var root = Build();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var request = GroupedContinuationProbe.Request(root, execution, 1, 1, 2, 2);
        static OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var a = GroupedContinuationProbe.Batch(InstanceId.Parse(Guid.NewGuid().ToString()), execution, Wake(), Wake(), Wake());
        Assert.True((await events.AppendAsync(a, token)).IsSuccess);
        await SqlServerTestRecords.ChangeWorkAsync(await database.CreateDocumentsAsync(schema),
            "worker_instance=null,payload_json=json_modify(payload_json,'$.write.workerInstanceId',null) where rn=2",
            Guid.Empty, token);
        Assert.Equal([a.OutboxRecords[0].OutboxRecordId, a.OutboxRecords[2].OutboxRecordId],
            (await store.ClaimAsync(request, token)).Select(row => row.OutboxRecordId));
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
        var documents = await database.CreateDocumentsAsync(schema);
        async Task<long[]> FirstTurnsAsync() => (await SqlServerTestRecords.ReadAsync(documents, token)).Outbox
            .Where(row => row.InstanceId.Value == first.Value).Select(row => row.WorkerTurn).Order().ToArray();
        var originalTurns = await FirstTurnsAsync();
        Assert.Equal(2, originalTurns.Length);

        // Between ranking and the final capability check, a writer must be able
        // to lock an unrelated authority but cannot take the selected authority.
        await using (var reader = new SqlConnection(database.ConnectionString))
        {
            await reader.OpenAsync(token);
            await using var claim = (SqlTransaction)await reader.BeginTransactionAsync(token);
            var records = new SqlServerWorkflowRecords(reader, claim, $"[{schema}].");
            await records.LoadWorkAsync(request, null, null, 0, null, token);
            Assert.Equal(a.OutboxRecords.Select(row => row.OutboxRecordId),
                records.Snapshot().Outbox.OrderBy(row => row.WorkerTurn).Select(row => row.Write.OutboxRecordId));
            await using var writer = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await using var probe = connection.CreateCommand();
            probe.Transaction = writer;
            probe.CommandText = $"select payload from [{schema}].[orcacore_instance_authority] " +
                "with (xlock, rowlock, nowait, forceseek) where instance_id = @id";
            probe.Parameters.Add(new SqlParameter("@id", second.Value));
            Assert.NotNull(await probe.ExecuteScalarAsync(token));
            probe.Parameters["@id"].Value = first.Value;
            var conflict = await Assert.ThrowsAsync<SqlException>(() => probe.ExecuteScalarAsync(token));
            Assert.Equal(1222, conflict.Number);
            await writer.RollbackAsync(token);
            await claim.RollbackAsync(token);
        }

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select payload from [{schema}].[orcacore_instance_authority] " +
            "with (updlock, rowlock, forceseek) where instance_id = @id";
        command.Parameters.Add(new SqlParameter("@id", first.Value));
        Assert.NotNull(await command.ExecuteScalarAsync(token));
        // An update reservation is readable during discovery. Refill when the
        // selected head cannot be pinned, even before the writer changes it.
        var selected = await store.ClaimAsync(request, token);
        Assert.Equal(b.OutboxRecords.Select(row => row.OutboxRecordId), selected.Select(row => row.OutboxRecordId));
        Assert.Equal(originalTurns, await FirstTurnsAsync());
        foreach (var row in selected)
            Assert.True(await store.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, token));
        command.CommandText = command.CommandText.Replace("updlock", "xlock", StringComparison.Ordinal);
        Assert.NotNull(await command.ExecuteScalarAsync(token));
        var underExclusive = await store.ClaimAsync(request, token);
        Assert.Equal(b.OutboxRecords.Select(row => row.OutboxRecordId), underExclusive.Select(row => row.OutboxRecordId));
        foreach (var row in underExclusive)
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
            await using var name = new SqlCommand(
                $"select concat(N'orcacore:',object_id(N'[{schema}].orcacore_execution_store'),N':selection:continuation')",
                connection, transaction);
            await SqlServerSchema.AcquireTransactionLockAsync(connection, transaction,
                Assert.IsType<string>(await name.ExecuteScalarAsync(token)), token);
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
    public async Task UnrepairableFirstOwnerDoesNotStarveRepairableSecond()
    {
        await using var first = Build();
        await WorkerSelectionCertification.VerifyRepairAsync(first, TestContext.Current.CancellationToken, blockedPrefix: true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task UncommittedUnrelatedInsertLeavesExistingStreamClaimable(bool snapshot, bool existing)
    {
        var token = TestContext.Current.CancellationToken;
        var target = new SqlConnectionStringBuilder(database.ConnectionString);
        if (snapshot)
        {
            target.InitialCatalog = "rcsi_" + Guid.NewGuid().ToString("N");
            await using var admin = new SqlConnection(database.ConnectionString);
            await admin.OpenAsync(token);
            await using var create = admin.CreateCommand();
            create.CommandText = $"create database [{target.InitialCatalog}]";
            await create.ExecuteNonQueryAsync(token);
            create.CommandText = $"alter database [{target.InitialCatalog}] set read_committed_snapshot on";
            await create.ExecuteNonQueryAsync(token);
        }
        await using var root = new ServiceCollection()
            .AddOrcaCoreSqlServerDurableProvider(new(target.ConnectionString, schema)).BuildServiceProvider();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var request = GroupedContinuationProbe.Request(root, "plan", 1, 0, 1, 1);
        var locked = InstanceId.Parse(Guid.NewGuid().ToString());
        if (existing)
        {
            var prior = GroupedContinuationProbe.Batch(locked, "plan", new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]));
            Assert.True((await events.AppendAsync(prior, token)).IsSuccess);
        }
        var row = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        var batch = GroupedContinuationProbe.Batch(InstanceId.Parse(Guid.NewGuid().ToString()), "plan", row);
        Assert.True((await events.AppendAsync(batch, token)).IsSuccess);
        await using var connection = new SqlConnection(target.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            declare @new nvarchar(36)=convert(nvarchar(36),newid());
            insert [{schema}].orcacore_workflow_records
                (family,key_text,key_digest,record_id,instance_id,state,lane,worker_turn,payload_json)
            select family,@new,hashbytes('SHA2_256',@new),@new,@owner,state,lane,worker_turn,
                json_modify(json_modify(payload_json,'$.instanceId',convert(nvarchar(36),@owner)),'$.write.outboxRecordId',@new)
            from [{schema}].orcacore_workflow_records where family='outbox' and instance_id=@source
            """;
        command.Parameters.AddWithValue("@source", batch.StreamId.InstanceId.Value);
        command.Parameters.AddWithValue("@owner", locked.Value);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        Assert.Equal(row.OutboxRecordId, Assert.Single(await store.ClaimAsync(request, token)).OutboxRecordId);
        await transaction.RollbackAsync(token);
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
            // synthetic population in one isolated initialization transaction.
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
            using var bulk = new SqlBulkCopy(database.ConnectionString, SqlBulkCopyOptions.CheckConstraints)
                { DestinationTableName = $"[{schema}].[orcacore_instance_authority]" };
            await bulk.WriteToServerAsync(rows, token);
            await SqlServerTestRecords.ImportAsync(documents, engine, token);
        }

        async Task CheckUnsupported()
        {
            var snapshot = await SqlServerTestRecords.ReadAsync(documents, token);
            Assert.Equal(prefix * 2, snapshot.Outbox.Count(row => row.Write.DispatchAttempt == 0 &&
                row.ClaimedUntil is null && row.State == OutboxRecordState.Pending));
            Assert.Equal(prefix, snapshot.Inbox.Count(row => row.Envelope?.Route.DefinitionVersion?.Value == 2 &&
                row.State == InboxRecordState.Received && row.HandoffFailureCount == 1 && row.PoisonCode is null));
            Assert.Equal(prefix, snapshot.StartIntents.Count(intent => intent.DefinitionVersion.Value == 2 &&
                intent.State == InboxStartIntentState.Pending));
        }
    }
}
