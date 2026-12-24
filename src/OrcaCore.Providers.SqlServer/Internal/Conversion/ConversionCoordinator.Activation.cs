using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.Conversion.CutoverCommand;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal sealed partial class ConversionCoordinator
{
    private async Task<bool> TargetExistsAsync(CutoverLocation location, CancellationToken token)
    {
        await using var connection = new SqlConnection(ConnectionString(location.Target));
        await connection.OpenAsync(token).ConfigureAwait(false);
        await using var command = new SqlCommand("""
            select case when object_id(@marker,'U') is not null then 1
                        when schema_id(@schema) is null and not exists (select 1 from sys.objects where is_ms_shipped=0)
                        then 0 else -1 end
            """, connection);
        command.Parameters.AddWithValue("@schema", location.Schema);
        command.Parameters.AddWithValue("@marker", SqlServerSchema.QuoteSchema(location.Schema) + ".orcacore_activation");
        var state = (int)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
        Require(state >= 0, "The target is neither empty nor an existing import.");
        return state == 1;
    }

    private static async Task<(Guid Store, byte[]? Receipt)> CheckTargetAsync(
        OfflineStore target, ConversionManifest plan, byte[] digest, CancellationToken token)
    {
        var fenced = await FenceAsync(target, plan.Location.Target, false, token).ConfigureAwait(false);
        Require(fenced.Id == plan.Backup.TargetId, "Target identity changed.");
        await SqlServerSchema.VerifyShapeAsync(target.Connection, target.Transaction, plan.Location.Schema, token)
            .ConfigureAwait(false);
        await using var command = target.Command($"""
            select a.incarnation,a.reconciliation_digest from {target.Prefix}orcacore_activation a with (updlock,holdlock)
            join {target.Prefix}orcacore_execution_store s on s.incarnation=a.incarnation and s.singleton=a.singleton
            where s.protocol=2 and s.singleton=1 and a.source_incarnation=@prior and a.source_digest=@digest
              and a.target_object=object_id(@marker,N'U')
              and convert(varbinary(256),a.target_schema)=convert(varbinary(256),object_schema_name(a.target_object))
              and convert(varbinary(256),a.target_database)=convert(varbinary(256),db_name())
              and a.journal_digest=0x{SqlServerActivation.JournalDigest} and a.shape_digest=0x{SqlServerActivation.ShapeDigest}
              and (select count(*) from {target.Prefix}orcacore_migrations)=1
              and exists (select 1 from {target.Prefix}orcacore_migrations
                          where convert(varbinary(400),migration_id)=convert(varbinary(400),N'001_initial')
                            and convert(binary(64),content_digest)=convert(binary(64),'{SqlServerActivation.JournalDigest}'))
            """);
        command.Parameters.AddWithValue("@digest", digest);
        command.Parameters.AddWithValue("@prior", plan.Backup.SourceStore);
        command.Parameters.AddWithValue("@marker", target.Prefix + "orcacore_activation");
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        Require(await reader.ReadAsync(token).ConfigureAwait(false) && reader.GetGuid(0) != Guid.Empty,
            "Changed target or import manifest.");
        return (reader.GetGuid(0), reader.IsDBNull(1) ? null : (byte[])reader.GetValue(1));
    }

    private static async Task EmptyAsync(OfflineStore store, CancellationToken token)
    {
        string[] empty =
        [
            "orcacore_workflow_records", "orcacore_stream_heads", "orcacore_stream_events", "orcacore_subscription_members",
            "orcacore_contract_bindings", "orcacore_instance_authority", "orcacore_ordinary_budgets", "orcacore_ordinary_waits", "orcacore_provider_state", "dag_runs",
            "dag_run_nodes", "dag_run_events", "dag_run_operations", "dag_run_lease_requests", "dag_run_subscriptions"
        ];
        var predicates = string.Join(" and ", empty.Select(name => $"not exists (select 1 from {store.Prefix}{name})"));
        await using var command = store.Command($"""
            select case when {predicates} and exists
              (select 1 from {store.Prefix}orcacore_acceptance where singleton=1 and high_water=0) then 1 else 0 end
            """);
        Require(await command.ExecuteScalarAsync(token).ConfigureAwait(false) is 1, "Import would overwrite existing data.");
    }

    private static async Task<long> TurnAsync(OfflineStore store, CancellationToken token)
    {
        await using var command = store.Command("""
            select case when last_used_value is null and convert(bigint,current_value)=1 then 0
                        else convert(bigint,current_value) end
            from sys.sequences where object_id=object_id(@name) and is_exhausted=0
            """);
        command.Parameters.AddWithValue("@name", store.Prefix + "orcacore_worker_turn");
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is long turn ? turn
            : throw new InvalidDataException("Invalid worker sequence.");
    }

    // SQL Server never rolls sequence reservations back. The only permitted retry state is the exact
    // previous reservation. NEXT VALUE FOR leaves a last_used_value that distinguishes one from unused.
    private static async Task AdvanceAsync(OfflineStore target, long highWater, CancellationToken token)
    {
        var previous = await TurnAsync(target, token).ConfigureAwait(false);
        if (previous == highWater) return;
        Require(previous == 0 && highWater > 0, "Unexpected sequence reservation.");
        await using var command = target.Command(highWater == 1
            ? $"select next value for {target.Prefix}orcacore_worker_turn"
            : """
              declare @first sql_variant,@last sql_variant;
              exec sys.sp_sequence_get_range @sequence_name=@name,@range_size=@size,
                  @range_first_value=@first output,@range_last_value=@last output;
              if convert(bigint,@first)<>1 or convert(bigint,@last)<>@size
                  throw 51000,'Unexpected worker turn allocation.',1;
              """);
        command.Parameters.AddWithValue("@name", target.Prefix + "orcacore_worker_turn");
        command.Parameters.AddWithValue("@size", highWater);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        Require(await TurnAsync(target, token).ConfigureAwait(false) == highWater, "Worker ceiling not preserved.");
    }

    private static async Task<byte[]> ReconciliationAsync(OfflineStore target, ConversionManifest plan,
        Witnesses witnesses, CancellationToken token)
    {
        var physical = await PhysicalDigestAsync(target, true, token).ConfigureAwait(false);
        var ceiling = await TurnAsync(target, token).ConfigureAwait(false);
        Require(ceiling == plan.WorkerHighWater, "Target advanced beyond cutover. Forward recovery only.");
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { phase = "reconciled-v1", physical, ceiling, plan, witnesses }, Strict));
    }

    private static async Task PublishAsync(OfflineStore target, Guid incarnation, byte[] digest, byte[] receipt,
        CancellationToken token)
    {
        // The CHECK constraint forbids storing partial reconciliation. Derive the final seal and receipt
        // together on the one locked blocked row, in the same transaction as all durable data.
        await using var command = target.Command($"""
            update m set reconciliation_digest=@receipt,seal={SqlServerActivation.Seal}
            from {target.Prefix}orcacore_activation m
            cross apply (select m.incarnation,m.target_object,m.target_schema,m.target_database,
                m.journal_digest,m.shape_digest,m.source_incarnation,m.source_digest,@receipt as reconciliation_digest) a
            where m.singleton=1 and m.incarnation=@store and m.source_digest=@digest
              and m.seal is null and m.reconciliation_digest is null
            """);
        command.Parameters.AddWithValue("@receipt", receipt);
        command.Parameters.AddWithValue("@digest", digest);
        command.Parameters.AddWithValue("@store", incarnation);
        Require(await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1, "Activation compare-and-set failed.");
    }

    private static async Task VerifyPublicationAsync(OfflineStore target, ConversionManifest plan, Guid store,
        byte[] receipt, Witnesses witnesses, CancellationToken token)
    {
        var id = await SqlServerActivation.RequireAsync(target.Connection, target.Transaction, target.Prefix, token)
            .ConfigureAwait(false);
        var actual = await ReconciliationAsync(target, plan, witnesses, token).ConfigureAwait(false);
        Require(id == store && actual.SequenceEqual(receipt), "Target changed after publication. Forward recovery only.");
    }
}
