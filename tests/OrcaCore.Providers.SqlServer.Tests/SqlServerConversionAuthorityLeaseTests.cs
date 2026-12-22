using System.Data;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.Providers.SqlServer.Internal.Conversion;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

public sealed partial class SqlServerConversionAuthorityTests
{
    [Fact]
    public async Task PurgedProtectedTombstone_RetainsProofAcrossReleaseEvidencePurge()
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        await ResourceSettlementCertification.PurgeProtectedAsync(
            () => new ServiceCollection().AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)),
            typeof(SqlServerDurableProviderOptions), (removed, token) =>
                CheckPredecessorAsync(new(database.ConnectionString, schema), true, removed, token));
    }

    private async Task CheckPredecessorAsync(SqlServerStateDocumentStore active, bool purged, bool evidenceRemoved,
        CancellationToken token)
    {
        var schema = SqlServerContainerFixture.CreateSchemaName();
        await SqlServerConversionFixture.CreateLegacyAsync(database.ConnectionString, schema, token);
        var snapshot = await SqlServerTestRecords.ReadAsync(active, token);
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var legacy = new OfflineStore(connection, tx, $"[{schema}].");
        var source = legacy with { Prefix = $"[{active.Schema}]." };
        await LegacyDocuments.CopyAsync(source, legacy, token);
        await using var seed = legacy.Command($"""
            update {legacy.Prefix}orcacore_execution_store set incarnation=(select incarnation from {source.Prefix}orcacore_execution_store);
            insert {legacy.Prefix}orcacore_instance_authority(instance_id,payload,recover_at)
                select instance_id,payload,recover_at from {source.Prefix}orcacore_instance_authority;
            insert {legacy.Prefix}orcacore_provider_state values(N'workflow',7,2,@workflow,sysdatetimeoffset());
            select payload_json from {legacy.Prefix}orcacore_provider_state where state_key=N'resource-governance'
            """);
        seed.Parameters.AddWithValue("@workflow", WorkflowRecord.Json(snapshot));
        var governance = JsonNode.Parse(Assert.IsType<string>(await seed.ExecuteScalarAsync(token)))!;
        var records = governance["streams"]![0]!["records"]!.AsArray();
        var head = records[^1]!;
        var envelope = JsonNode.Parse(Convert.FromBase64String(head["payload"]!.GetValue<string>()))!;
        async Task InspectAsync()
        {
            var decoded = await LegacyDocuments.ReadAsync(legacy, long.MaxValue - 1, token);
            await LegacyAuthority.InventoryAsync(legacy, decoded, token);
        }
        await InspectAsync();
        tx.Save("healthy");
        await using var remove = legacy.Command($"delete from {legacy.Prefix}orcacore_provider_state where state_key=N'resource-governance'");
        await remove.ExecuteNonQueryAsync(token);
        await Assert.ThrowsAsync<InvalidDataException>(InspectAsync);
        tx.Rollback("healthy");
        async Task AssertDamagedAsync()
        {
            tx.Save("healthy");
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(envelope);
            head["payload"] = Convert.ToBase64String(bytes);
            head["checksum"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await using var change = legacy.Command($"update {legacy.Prefix}orcacore_provider_state set payload_json=@json where state_key=N'resource-governance'");
            change.Parameters.AddWithValue("@json", governance.ToJsonString());
            await change.ExecuteNonQueryAsync(token);
            await Assert.ThrowsAsync<InvalidDataException>(InspectAsync);
            await Assert.ThrowsAsync<InvalidDataException>(() => LegacyAuthority.InventoryAsync(legacy, snapshot, token));
            tx.Rollback("healthy");
        }
        if (purged)
        {
            tx.Save("healthy");
            await using var damage = legacy.Command($$"""
                update {{legacy.Prefix}}orcacore_instance_authority
                set payload=json_modify(payload,'$.DispositionReceipts',json_query('{}'))
                """);
            await damage.ExecuteNonQueryAsync(token);
            await Assert.ThrowsAsync<InvalidDataException>(InspectAsync);
            tx.Rollback("healthy");
            if (!evidenceRemoved) return;
            Assert.Equal("release-evidence-purged", envelope["Operation"]!.GetValue<string>());
            envelope["Operation"] = "resized";
            await AssertDamagedAsync();
        }
        else
        {
            var state = envelope["State"]!;
            Assert.NotEmpty(state["Tickets"]!.AsArray());
            Assert.NotEmpty(state["ReservationProvenance"]!.AsArray().Concat(state["OwnershipConfirmations"]!.AsArray()));
            // Even mutually consistent governance proofs must match the
            // original acquisition recorded in the workflow stream.
            var saved = state.DeepClone();
            var previous = state["Tickets"]![0]!["TicketId"]!.GetValue<string>();
            var substitute = Guid.NewGuid().ToString("N");
            var proofs = state["ReservationProvenance"]!.AsArray().Concat(state["OwnershipConfirmations"]!.AsArray());
            foreach (var ticket in state["Tickets"]!.AsArray().Concat(proofs.SelectMany(p => p!["Tickets"]!.AsArray())))
                if (ticket!["TicketId"]!.GetValue<string>() == previous) ticket["TicketId"] = substitute;
            await AssertDamagedAsync();
            envelope["State"] = state = saved;
            state["Tickets"] = new JsonArray();
            await AssertDamagedAsync();
            state["ReservationProvenance"] = new JsonArray();
            state["OwnershipConfirmations"] = new JsonArray();
            await AssertDamagedAsync();
        }
    }
}
