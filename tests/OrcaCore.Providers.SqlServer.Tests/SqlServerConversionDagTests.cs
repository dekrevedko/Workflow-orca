using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.Providers.SqlServer.Internal.Conversion;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerConversionDagTests(SqlServerContainerFixture database)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly string source = SqlServerContainerFixture.CreateSchemaName();
    private readonly string target = SqlServerContainerFixture.CreateSchemaName();

    [Fact]
    public async Task CompleteHistoryRetainsDutiesGapsAndConsumedFencesAcrossRetry()
    {
        var seed = await SeedAsync();
        var heads = new Dictionary<Guid, long> { [seed.Fence.RunId] = 2 };
        await using var from = new SqlConnection(database.ConnectionString);
        await using var to = new SqlConnection(database.ConnectionString);
        await from.OpenAsync(Token);
        await to.OpenAsync(Token);
        var floor = DateTimeOffset.UtcNow.AddHours(1);
        var legacy = new SqlServerWorkflowStateEngine(seed.Workflow) { ClaimTime = floor };
        var request = new OutboxClaimRequest(5, floor, TimeSpan.FromMinutes(1))
            { KindSelector = OutboxKindSelector.Including("dag-child-start-v1") };
        var oldClaim = Assert.Single(await legacy.ClaimAsync(request, Token));
        await using (var gaps = new SqlCommand($"""
            dbcc checkident ('[{source}].dag_runs',reseed,502) with no_infomsgs;
            dbcc checkident ('[{source}].dag_run_lease_requests',reseed,903) with no_infomsgs;
            insert [{source}].orcacore_provider_state values (N'workflow',2,2,@workflow,sysdatetimeoffset());
            """, from))
        {
            gaps.Parameters.AddWithValue("@workflow", WorkflowRecord.Json(legacy.Capture()));
            await gaps.ExecuteNonQueryAsync(Token);
        }
        await using (var turn = new SqlCommand($"select next value for [{target}].orcacore_worker_turn", to))
            Assert.Equal(1L, await turn.ExecuteScalarAsync(Token));
        await using var read = (SqlTransaction)await from.BeginTransactionAsync(IsolationLevel.Serializable, Token);
        var original = new OfflineStore(from, read, $"[{source}].");
        var snapshot = await LegacyDocuments.ReadAsync(original, 1, Token);
        var claim = Assert.Single(await LegacyAuthority.InventoryAsync(original, snapshot, Token));
        var proof = new RetirementProof([claim with { Evidence = new string('d', 64), Disposition = "retired" }]);
        await using var oldStore = original.Command($"select incarnation from [{source}].orcacore_execution_store");
        var oldId = Assert.IsType<Guid>(await oldStore.ExecuteScalarAsync(Token));

        byte[]? witness = null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await using var write = (SqlTransaction)await to.BeginTransactionAsync(IsolationLevel.Serializable, Token);
            var blocked = new OfflineStore(to, write, $"[{target}].");
            await ExecuteAsync(blocked, "set lock_timeout 5000");
            await using var newStore = blocked.Command($"select incarnation from [{target}].orcacore_execution_store");
            var newId = Assert.IsType<Guid>(await newStore.ExecuteScalarAsync(Token));
            var expected = await LegacyAuthority.RotateAsync(original, blocked, snapshot, oldId, newId, floor, proof, Token);
            await new SqlServerWorkflowRecords(to, write, blocked.Prefix).ImportAsync(expected, Token);
            var digest = await LegacyDag.CopyAndVerifyAsync(original, blocked, heads, expected, Token);
            Assert.Equal(32, digest.Length);
            Assert.Equal(digest, await LegacyDag.VerifyAsync(original, blocked, heads, expected, Token));
            if (attempt == 1)
            {
                witness = digest;
                await ExecuteAsync(blocked, $"delete from [{target}].orcacore_workflow_records where family='outbox'");
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    LegacyDag.VerifyAsync(original, blocked, heads, expected, Token));
                await write.RollbackAsync(Token);
                continue;
            }
            Assert.Equal(witness, digest);
            await SealFixtureAsync(blocked, digest);
            await write.CommitAsync(Token);
        }

        await read.RollbackAsync(Token);
        var store = new SqlServerWorkflowStore(await database.CreateDocumentsAsync(target), TimeProvider.System);
        var fence = seed.Fence;
        var stale = new DagRunLeaseRequestV1(fence.RunId, fence.OwnerId, fence.RequestId,
            DagRunLeasePurposeV1.Admission, fence.Token, TimeSpan.FromSeconds(5));
        store.DagTransactionClock.TestUtcNow = () => DateTimeOffset.UnixEpoch;
        async Task RefuseStaleAppend()
        {
            var changed = seed.Batch.DagRun!.Records[0] with { OperationId = Guid.NewGuid() };
            var staleBatch = seed.Batch with
            {
                ExpectedVersion = new(2),
                DagRun = seed.Batch.DagRun with
                {
                    OperationId = changed.OperationId, Records = [changed],
                    OperationFingerprint = DagRunStoreRules.OperationFingerprint([changed], seed.Batch.OutboxRecords)
                }
            };
            var rejected = await store.AppendAsync(staleBatch, Token);
            Assert.True(rejected.IsFailure);
            Assert.StartsWith("DAG_STALE_FENCE:", rejected.Error.Message);
        }
        await RefuseStaleAppend();
        Assert.Equal(DagRunLeaseOutcomeV1.StaleFence, (await store.RenewDagRunLeaseAsync(stale, Token)).Outcome);
        var next = stale with { OwnerId = Guid.NewGuid(), RequestId = Guid.NewGuid(), ExpectedFence = null };
        var grant = await store.AcquireDagRunLeaseAsync(next, Token);
        Assert.Equal(904, grant.QueueSequence);
        Assert.Equal(fence.Token + 1, grant.Fence!.Token);
        await RefuseStaleAppend();
        Assert.Equal(DagRunLeaseOutcomeV1.StaleFence, (await store.RenewDagRunLeaseAsync(stale, Token)).Outcome);
        await store.ReleaseDagRunLeaseAsync(fence, Token);
        Assert.Equal(DagRunLeaseOutcomeV1.Granted, (await store.RenewDagRunLeaseAsync(
            next with { ExpectedFence = grant.Fence.Token }, Token)).Outcome);
        Assert.True((await store.AppendAsync(seed.Batch, Token)).IsSuccess);
        async Task RefuseOldClaim()
        {
            Assert.False(await store.ReleaseAsync(oldClaim.OutboxRecordId, oldClaim.DispatchAttempt, Token));
            Assert.False(await store.MarkAsync(oldClaim.OutboxRecordId, oldClaim.DispatchAttempt, OutboxRecordState.Dispatched, Token));
        }
        await RefuseOldClaim();
        var duty = Assert.Single(await store.ClaimAsync(request, Token));
        await RefuseOldClaim();
        Assert.Equal(oldClaim.DispatchAttempt + 1, duty.DispatchAttempt);
        Assert.Equal(Assert.Single(seed.Batch.OutboxRecords).OutboxRecordId, duty.OutboxRecordId);
        await using var high = new SqlCommand($"select convert(bigint,ident_current('[{target}].dag_runs'))", to);
        Assert.Equal(502L, await high.ExecuteScalarAsync(Token));
    }

    // Fixture-only activation after replay, so the normal cold provider must validate the receipt.
    private static Task SealFixtureAsync(OfflineStore blocked, byte[] digest) =>
        ExecuteAsync(blocked, $"""
            update t set reconciliation_digest=a.reconciliation_digest, seal={SqlServerSchema.ActivationSeal}
            from {blocked.Prefix}orcacore_activation t cross apply (select t.incarnation,t.target_object,t.target_schema,
                t.target_database,t.journal_digest,t.shape_digest,t.source_incarnation,t.source_digest,
                convert(binary(32),0x{Convert.ToHexString(digest)}) as reconciliation_digest) a;
            """);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyAllocatedIdentityDoesNotReuseLastPosition(bool emptyRuns)
    {
        var seed = await SeedAsync(prefixOnly: true);
        var heads = new Dictionary<Guid, long>();
        if (!emptyRuns) heads.Add(seed.Fence.RunId, 1);
        await using var from = new SqlConnection(database.ConnectionString);
        await using var to = new SqlConnection(database.ConnectionString);
        await from.OpenAsync(Token);
        await to.OpenAsync(Token);
        // Reproduce the physical counters left behind when an insert rolls back.
        var clear = emptyRuns
            ? $"""
                truncate table [{source}].dag_run_lease_requests;
                delete [{source}].dag_run_operations;
                delete [{source}].dag_run_events;
                delete [{source}].dag_run_nodes;
                delete [{source}].dag_runs;
                dbcc checkident ('[{source}].dag_runs',reseed,23) with no_infomsgs;
                """
            : $"""
                delete [{source}].dag_run_lease_requests;
                update [{source}].dag_runs set owner_fence=0;
                dbcc checkident ('[{source}].dag_run_lease_requests',reseed,23) with no_infomsgs;
                """;
        await using (var command = new SqlCommand(clear, from))
            await command.ExecuteNonQueryAsync(Token);
        await using var read = (SqlTransaction)await from.BeginTransactionAsync(IsolationLevel.Serializable, Token);
        await using var write = (SqlTransaction)await to.BeginTransactionAsync(IsolationLevel.Serializable, Token);
        var original = new OfflineStore(from, read, $"[{source}].");
        var blocked = new OfflineStore(to, write, $"[{target}].");
        var expected = emptyRuns ? new SqlServerWorkflowStateEngine().Capture() : seed.Workflow;
        await new SqlServerWorkflowRecords(to, write, blocked.Prefix).ImportAsync(expected, Token);
        var digest = await LegacyDag.CopyAndVerifyAsync(original, blocked, heads, expected, Token);
        await SealFixtureAsync(blocked, digest);
        await write.CommitAsync(Token);
        await read.RollbackAsync(Token);
        var store = new SqlServerWorkflowStore(await database.CreateDocumentsAsync(target), TimeProvider.System);
        if (emptyRuns)
        {
            await DagRunCertification.CreationAndReplayAsync(store, Token);
            Assert.Equal(24, Assert.Single(await store.ListRecoverableDagRunsAsync(new(0, 10), Token)).CreationSequence);
        }
        else
        {
            var grant = await store.AcquireDagRunLeaseAsync(new(seed.Fence.RunId, Guid.NewGuid(), Guid.NewGuid(),
                DagRunLeasePurposeV1.Admission, null, TimeSpan.FromSeconds(5)), Token);
            Assert.Equal(24, grant.QueueSequence);
        }
    }

    [Theory]
    [InlineData("missing-run", "independent head inventory")]
    [InlineData("lost-suffix", "independent head inventory")]
    [InlineData("missing-receipt", "receipt-coordinate")]
    [InlineData("event", "record-framing")]
    [InlineData("projection", "(nodes)")]
    [InlineData("missing-child-duty", "DAG duties rejected")]
    [InlineData("low-identity", "Invalid DAG identity")]
    [InlineData("retained-owner", "Unresolved DAG lease")]
    [InlineData("retained-waiter", "Unresolved DAG lease")]
    [InlineData("expired-observer", "Unresolved DAG lease")]
    [InlineData("orphan-observer", "Unowned DAG duty")]
    public async Task RejectsIncompleteOrUndrainedHistoryEvenWhenCopiesAgree(string defect, string reason)
    {
        var seed = await SeedAsync(defect == "lost-suffix", defect == "retained-owner");
        var heads = new Dictionary<Guid, long> { [seed.Fence.RunId] = 2 };
        await using var from = new SqlConnection(database.ConnectionString);
        await using var to = new SqlConnection(database.ConnectionString);
        await from.OpenAsync(Token);
        await to.OpenAsync(Token);
        await using var read = (SqlTransaction)await from.BeginTransactionAsync(IsolationLevel.Serializable, Token);
        await using var write = (SqlTransaction)await to.BeginTransactionAsync(IsolationLevel.Serializable, Token);
        var original = new OfflineStore(from, read, $"[{source}].");
        var blocked = new OfflineStore(to, write, $"[{target}].");
        var expected = seed.Workflow;
        if (defect == "missing-run") heads.Clear();
        if (defect == "missing-child-duty")
            expected = expected with { Outbox = expected.Outbox.Where(r => r.Write.Kind != "dag-child-start-v1").ToArray() };
        if (defect == "orphan-observer")
            expected = expected with
            {
                Outbox = [.. expected.Outbox, new(InstanceId.Parse(Guid.NewGuid().ToString("D")),
                    new(OutboxRecordId.New(), "application", [1])
                        { DagRunSubscriptionId = Guid.NewGuid(), RecipientHostId = Guid.NewGuid() },
                    OutboxRecordState.Pending, ObserverVersion: 1)]
            };
        var sql = defect switch
        {
            "missing-receipt" => $"delete [{source}].dag_run_operations where result_version=2",
            "event" => $"update [{source}].dag_run_events set payload=0x01 where stream_version=1",
            "projection" => $"update [{source}].dag_run_nodes set input_bytes=0x42",
            "low-identity" => $"dbcc checkident ('[{source}].dag_runs',reseed,0) with no_infomsgs",
            "expired-observer" => $"insert [{source}].dag_run_subscriptions select newid(),newid(),run_id,0,'2000-01-01' from [{source}].dag_runs",
            "retained-waiter" => $"""
                insert [{source}].dag_run_lease_requests(run_id,request_id,owner_id,purpose,state,wait_expires_at)
                select run_id,newid(),newid(),'Admission','Waiting','2000-01-01' from [{source}].dag_runs
                """,
            _ => null
        };
        if (sql is not null) await ExecuteAsync(original, sql);
        await new SqlServerWorkflowRecords(to, write, blocked.Prefix).ImportAsync(expected, Token);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LegacyDag.CopyAndVerifyAsync(original, blocked, heads, expected, Token));
        Assert.Contains(reason, error.Message);
    }

    private static async Task ExecuteAsync(OfflineStore store, string sql)
    {
        await using var command = store.Command(sql);
        await command.ExecuteNonQueryAsync(Token);
    }

    // Exercise the frozen predecessor DDL with the common relational DAG writer. Capture the old
    // document's outbox at the workflow transaction boundary without initializing a new schema.
    private sealed class LegacyOutbox : IDagRunWorkflowTransaction
    {
        internal SqlServerWorkflowStateEngine Engine { get; } = new();
        public Task<bool> WorkflowExistsAsync(Guid id, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task AddOutboxAsync(DagRunStoredState run, CancellationToken cancellationToken)
        {
            Assert.True(Engine.AddDagOutbox(run));
            return Task.CompletedTask;
        }

        public Task<bool> PruneObserverAsync(DagRunObserverRow observer, DateTimeOffset now,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private async Task<(DagRunFenceV1 Fence, ProviderCommitBatch Batch, SqlServerWorkflowStateEngine.StateSnapshot Workflow)>
        SeedAsync(bool prefixOnly = false, bool held = false)
    {
        var old = await SqlServerConversionFixture.CreateLegacyAsync(database.ConnectionString, source, Token);
        await new SqlServerSchema(database.ConnectionString, target).CreateImportAsync(old, new byte[32], Token);
        return await WriteDagAsync(database.ConnectionString, source, prefixOnly, held, Token);
    }

    internal static async Task<(string WorkflowJson, IReadOnlyDictionary<Guid, long> Heads)> SeedDagAsync(
        string connectionString, string schema, CancellationToken token)
    {
        var seed = await WriteDagAsync(connectionString, schema, false, false, token);
        return (WorkflowRecord.Json(seed.Workflow), new Dictionary<Guid, long> { [seed.Fence.RunId] = 2 });
    }

    private static async Task<(DagRunFenceV1 Fence, ProviderCommitBatch Batch, SqlServerWorkflowStateEngine.StateSnapshot Workflow)>
        WriteDagAsync(string connectionString, string schema, bool prefixOnly, bool held, CancellationToken token)
    {
        var outbox = new LegacyOutbox();
        var now = DateTimeOffset.UtcNow;
        var writer = new DagRunSqlStore(() => new SqlConnection(connectionString), true, SqlServerSchema.QuoteSchema(schema) + ".",
            new() { TestUtcNow = () => now }, _ => false,
            workflowFactory: (_, _, _, _) => Task.FromResult<IDagRunWorkflowTransaction>(outbox));
        var id = Guid.NewGuid();
        var binding = new DagRunBindingV1(DefinitionId.New(), DefinitionVersion.Initial, new string('A', 64));
        var contract = $"workflow:{binding.DefinitionId}:{binding.DefinitionVersion.Value}:input";
        var input = new DagRunValueV1(true, contract, "orcacore-json-v1", "42"u8.ToArray(),
            Convert.ToHexString(SHA256.HashData("42"u8)));
        var initial = new DagRunSnapshotV1(id, new(1), new(id.ToString("D")),
            new(binding, contract, [new(0, "first", binding, contract, null, [])]), input, DagRunStateV1.Running,
            [new(0, DagNodeStateV1.Ready, null, null, null, null, now, null, null)], now, now, null);
        var created = Batch(initial, new(1, DagRunRecordKindV1.Created, id, Guid.NewGuid(), new(1),
            DagRunStateV1.Running, initial, [], now, null), null, []);
        Assert.True((await writer.AppendAsync(created, token)).IsSuccess);
        var fence = (await writer.AcquireAsync(new(id, Guid.NewGuid(), Guid.NewGuid(), DagRunLeasePurposeV1.Admission,
            null, TimeSpan.FromSeconds(5)), token)).Fence!;
        var child = InstanceId.Parse(DagRunStateReducer.ChildId(id, 0).ToString("D"));
        var admission = new DagRunRecordV1(1, DagRunRecordKindV1.InputAdmitted, id, Guid.NewGuid(), new(2),
            DagRunStateV1.Running, null, [new(0, DagNodeStateV1.StartAuthorized, child, input, null, null, now, now, null)],
            now, null);
        var signal = Encoding.UTF8.GetBytes($"{{\"version\":1,\"runId\":\"{id:D}\",\"ordinal\":0}}");
        var batch = Batch(DagRunStateReducer.Apply(initial, admission), admission, fence,
            [new(OutboxRecordId.New(), "dag-child-start-v1", signal) { DagRunOwner = id }]);
        if (!prefixOnly) Assert.True((await writer.AppendAsync(batch, token)).IsSuccess);
        if (!held) Assert.Equal(DagRunLeaseOutcomeV1.Released, (await writer.ReleaseAsync(fence, token)).Outcome);
        return (fence, batch, outbox.Engine.Capture());
    }

    private static ProviderCommitBatch Batch(DagRunSnapshotV1 after, DagRunRecordV1 record, DagRunFenceV1? fence,
        IReadOnlyList<OutboxWrite> outbox)
    {
        var bytes = DagRunStoreRules.CheckpointBytes(after);
        return new()
        {
            StreamId = WorkflowStreamId.ForDagRun(after.RunId), ExpectedVersion = new(record.StreamVersion.Value - 1),
            OutboxRecords = outbox,
            DagRun = new(record.OperationId, DagRunStoreRules.OperationFingerprint([record], outbox), fence, [record],
                new(1, after.RunId, after.StreamVersion, DagRunStoreRules.CheckpointContentType, bytes,
                    DagRunStoreRules.Hash(bytes)))
        };
    }
}
