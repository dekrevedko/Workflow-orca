using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.Providers.SqlServer.Internal.Conversion;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed partial class SqlServerConversionAuthorityTests(SqlServerContainerFixture database)
{
    internal static string Empty(Guid store, Guid id) => SqlServerConversionAuthorityProbe.Empty(store, id);

    private static async Task<Guid> StoreAsync(OfflineStore store, CancellationToken token)
    {
        await using var command = store.Command($"select incarnation from {store.Prefix}orcacore_execution_store");
        return (Guid)(await command.ExecuteScalarAsync(token))!;
    }

    [Theory]
    [InlineData("conflict")]
    [InlineData("pending")]
    [InlineData("missing")]
    public async Task ConflictingOrUnresolvedEffectCannotBeRetired(string defect)
    {
        var token = TestContext.Current.CancellationToken;
        var documents = await database.CreateDocumentsAsync();
        var batch = SqlServerConversionAuthorityProbe.ProtectedBatch();
        var store = new SqlServerWorkflowStore(documents, TimeProvider.System);
        await SqlServerConversionAuthorityProbe.PrepareAsync(store, batch, batch.TimerSchedules.Single().FireAt, true, token);
        var current = await SqlServerTestRecords.ReadAsync(documents, token);
        var damaged = await SqlServerConversionAuthorityProbe.WithConflictingEvidenceAsync(store, batch.Checkpoint!, defect, token);
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var source = new OfflineStore(connection, transaction, $"[{documents.Schema}].");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LegacyAuthority.InventoryAsync(source, current with { Checkpoints = [damaged] }, token));
    }

    [Theory]
    [InlineData(ResourceSettlementCertification.StoreCut.BeforeAcceptance)]
    [InlineData(ResourceSettlementCertification.StoreCut.AfterAcceptance)]
    public async Task ProtectedConfirmation_PreservesCapacityAndHistoricalReceipts(ResourceSettlementCertification.StoreCut cut)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        await ResourceSettlementCertification.VerifyStoreCutAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), cut, async token =>
            {
                var from = new SqlServerStateDocumentStore(database.ConnectionString, schema);
                var to = await database.CreateDocumentsAsync();
                var original = await SqlServerTestRecords.ReadAsync(from, token);
                if (cut == ResourceSettlementCertification.StoreCut.BeforeAcceptance)
                    await CheckPredecessorAsync(from, purged: false, evidenceRemoved: false, token);
                await using var a = new SqlConnection(database.ConnectionString);
                await using var b = new SqlConnection(database.ConnectionString);
                await a.OpenAsync(token);
                await b.OpenAsync(token);
                await using var left = (SqlTransaction)await a.BeginTransactionAsync(IsolationLevel.Serializable, token);
                await using var right = (SqlTransaction)await b.BeginTransactionAsync(IsolationLevel.Serializable, token);
                var source = new OfflineStore(a, left, $"[{from.Schema}].");
                var target = new OfflineStore(b, right, $"[{to.Schema}].");
                var oldId = await StoreAsync(source, token);
                var freshId = await StoreAsync(target, token);
                await using var clock = source.Command($"""
                    select max(convert(datetimeoffset(7),json_value(payload,'$.Floor')))
                    from {source.Prefix}orcacore_instance_authority
                    """);
                var floor = ((DateTimeOffset)(await clock.ExecuteScalarAsync(token))!).ToUniversalTime();
                var claims = await LegacyAuthority.InventoryAsync(source, original, token);
                var proof = new RetirementProof(claims.Select(row => row with
                    { Disposition = "retired", Evidence = new string('d', 64) }).ToArray());
                await LegacyDocuments.CopyAsync(source, target, token);
                var rotated = await LegacyAuthority.RotateAsync(source, target, original, oldId, freshId, floor, proof, token);
                await new SqlServerWorkflowRecords(b, right, target.Prefix).ImportAsync(rotated, token);
                Task<byte[]> VerifyAsync() => LegacyAuthority.VerifyAsync(source, target, original, oldId, freshId, floor, proof, token);
                Assert.Equal(32, (await VerifyAsync()).Length);
                if (cut == ResourceSettlementCertification.StoreCut.AfterAcceptance)
                {
                    right.Save("verified");
                    await using var damage = target.Command($$"""
                        update {{target.Prefix}}orcacore_instance_authority
                        set payload=json_modify(payload,'$.DispositionReceipts',json_query('{}'))
                        """);
                    await damage.ExecuteNonQueryAsync(token);
                    await Assert.ThrowsAsync<InvalidDataException>(VerifyAsync);
                    right.Rollback("verified");
                }
                await right.CommitAsync(token);
                // This fixture replaces the predecessor's independent writer exclusion
                // with an invalid marker on the old host before reconnecting the driver.
                await using var fence = source.Command($"update {source.Prefix}orcacore_activation set seal=0x00");
                await fence.ExecuteNonQueryAsync(token);
                await left.CommitAsync(token);
                schema = to.Schema;
            });
    }

    [Theory]
    [InlineData("live")]
    [InlineData("expired")]
    [InlineData("missing-claim")]
    [InlineData("wrong-claim")]
    [InlineData("publication")]
    [InlineData("unsafe-publication")]
    [InlineData("old-floor")]
    [InlineData("exhausted-attempt")]
    [InlineData("missing-evidence")]
    [InlineData("unreturned")]
    [InlineData("changed-activity")]
    [InlineData("missing-head")]
    [InlineData("missing-wake")]
    [InlineData("changed-retirement")]
    [Trait("AC", "AC-695")]
    public async Task Rotation_RequiresExactProofAndRetiresCallbacksAndLeases(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        // Use the provider's real physical grant, dispatch, timer and outbox paths.
        // Coordinator tests separately establish the predecessor catalog and publication fence.
        var from = await database.CreateDocumentsAsync();
        var to = await database.CreateDocumentsAsync();
        var batch = SqlServerConversionAuthorityProbe.ProtectedBatch();
        var publication = scenario is "publication" or "unsafe-publication";
        if (publication)
            batch = batch with { OutboxRecords = [batch.OutboxRecords.Single() with { Kind = OutboxKinds.WorkflowEvent }] };
        var time = batch.TimerSchedules.Single().FireAt.AddMinutes(2);
        var floor = scenario == "live" ? time : time.AddDays(1);
        if (scenario == "old-floor") floor = time.AddSeconds(-1);
        var oldStore = new SqlServerWorkflowStore(from, TimeProvider.System);
        var verify = await SqlServerConversionAuthorityProbe.PrepareAsync(oldStore, batch, time, scenario != "unreturned", token);
        var unmanaged = ProviderNativeFaultCertification.WorkflowBatch() with { OutboxRecords = [], TimerSchedules = [] };
        Assert.True((await oldStore.AppendAsync(unmanaged, token)).IsSuccess);
        var original = await SqlServerTestRecords.ReadAsync(from, token);
        if (scenario == "exhausted-attempt")
        {
            var work = Assert.Single(original.Outbox);
            original = original with { Outbox = [work with { Write = work.Write with { DispatchAttempt = int.MaxValue } }] };
        }
        await using var a = new SqlConnection(database.ConnectionString);
        await using var b = new SqlConnection(database.ConnectionString);
        await a.OpenAsync(token);
        await b.OpenAsync(token);
        await using var left = (SqlTransaction)await a.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await using var right = (SqlTransaction)await b.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var source = new OfflineStore(a, left, $"[{from.Schema}].");
        var target = new OfflineStore(b, right, $"[{to.Schema}].");
        var oldId = await StoreAsync(source, token);
        var freshId = await StoreAsync(target, token);
        if (scenario is "changed-activity" or "missing-head")
        {
            var mutation = scenario == "changed-activity"
                ? "json_modify(payload,'$.Activity',json_query('{}'))"
                : "json_modify(payload,'strict $.ProtectedHead',null)";
            await using var corrupt = source.Command($"update {source.Prefix}orcacore_instance_authority set payload={mutation}");
            await corrupt.ExecuteNonQueryAsync(token);
        }

        async Task TransferAsync()
        {
            var inventory = await LegacyAuthority.InventoryAsync(source, original, token);
            Assert.Equal(["execution", publication ? "publication" : "outbox", "timer"],
                inventory.Select(row => row.Kind).Order().ToArray());
            var claims = inventory.Select(row => row with
            {
                Disposition = scenario == "publication" && row.Kind == "publication" ? "safe-to-retry" : "retired",
                Evidence = new string('e', 64)
            }).ToArray();
            if (scenario == "missing-claim") claims = claims.Where(row => row.Kind != "timer").ToArray();
            if (scenario == "wrong-claim") claims[0] = claims[0] with { Identity = new string('f', 64) };
            if (scenario == "missing-evidence") claims[0] = claims[0] with { Evidence = "" };
            var proof = new RetirementProof(claims);
            var rotated = await LegacyAuthority.RotateAsync(source, target, original, oldId, freshId, floor, proof, token);
            await new SqlServerWorkflowRecords(b, right, target.Prefix).ImportAsync(rotated, token);
            if (scenario is "missing-wake" or "changed-retirement")
            {
                await using var corrupt = target.Command(scenario == "missing-wake"
                    ? $"update {target.Prefix}orcacore_instance_authority set recover_at=null"
                    : $"update {target.Prefix}orcacore_workflow_records set timer_attempt=newid() where family='timer'");
                await corrupt.ExecuteNonQueryAsync(token);
            }
            var witness = await LegacyAuthority.VerifyAsync(source, target, original, oldId, freshId, floor, proof, token);
            Assert.Equal(32, witness.Length);
        }
        if (scenario is not ("live" or "expired" or "publication"))
        {
            await Assert.ThrowsAsync<InvalidDataException>(TransferAsync);
            return;
        }
        await TransferAsync();
        await right.CommitAsync(token);
        await left.CommitAsync(token);
        var reopened = new SqlServerWorkflowStore(new SqlServerStateDocumentStore(database.ConnectionString, to.Schema), TimeProvider.System);
        await verify(reopened);
        // A supervised owner must be fenced, while epoch zero must still admit
        // its original direct append and projection contracts.
        Assert.True((await reopened.AppendAsync(new ProviderCommitBatch
        {
            StreamId = unmanaged.StreamId, ExpectedVersion = unmanaged.Checkpoint!.StreamVersion
        }, token)).IsSuccess);
        await reopened.ApplyAsync(unmanaged.ProjectionOperations, token);
    }
}
