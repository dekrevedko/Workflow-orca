using System.Buffers.Binary;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

// Source and restored backup are fingerprinted by the coordinator. Reconcile every physical
// DAG row again against the target, and reduce the actual target records under the switch lock.
internal static partial class LegacyDag
{
    private sealed record Table(string Name, string Order, string? Identity = null);

    private static readonly Table[] Tables =
    [
        new("dag_runs", "creation_sequence", "creation_sequence"),
        new("dag_run_events", "run_id,stream_version"),
        new("dag_run_operations", "run_id,operation_id"),
        new("dag_run_nodes", "run_id,ordinal"),
        new("dag_run_lease_requests", "queue_sequence", "queue_sequence"),
        new("dag_run_subscriptions", "subscription_id")
    ];

    internal static async Task<byte[]> CopyAndVerifyAsync(OfflineStore source, OfflineStore target,
        IReadOnlyDictionary<Guid, long> trustedHeads, StateSnapshot expected, CancellationToken token)
    {
        _ = await RequireTargetAsync(source, target, true, token).ConfigureAwait(false);
        await RequireDrainedAsync(source, token).ConfigureAwait(false);
        foreach (var table in Tables)
        {
            await using var empty = target.Command($"select top (1) 1 from {target.Prefix}[{table.Name}] with (tablockx)");
            if (await empty.ExecuteScalarAsync(token).ConfigureAwait(false) is not null)
                throw new InvalidDataException("DAG conversion requires an empty target.");
        }
        foreach (var table in Tables)
            await CopyAsync(source, target, table, token).ConfigureAwait(false);
        return await VerifyAsync(source, target, trustedHeads, expected, token).ConfigureAwait(false);
    }

    internal static async Task<byte[]> VerifyAsync(OfflineStore source, OfflineStore target,
        IReadOnlyDictionary<Guid, long> trustedHeads, StateSnapshot expected, CancellationToken token)
    {
        var store = await RequireTargetAsync(source, target, false, token).ConfigureAwait(false);
        await RequireDrainedAsync(target, token).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("sqlserver-legacy-dag-v1"u8);
        hash.AppendData(store.ToByteArray());
        var number = new byte[8];
        foreach (var table in Tables)
        {
            var original = await source.HashAsync(table.Name, table.Order, token).ConfigureAwait(false);
            var copy = await target.HashAsync(table.Name, table.Order, token).ConfigureAwait(false);
            if (!original.AsSpan().SequenceEqual(copy))
                throw new InvalidDataException($"DAG physical witness differs for {table.Name}.");
            hash.AppendData(copy);
            if (table.Identity is null) continue;
            var high = await PositionAsync(source, table, token).ConfigureAwait(false);
            if (high != await PositionAsync(target, table, token).ConfigureAwait(false))
                throw new InvalidDataException($"DAG identity differs for {table.Name}.");
            BinaryPrimitives.WriteInt64LittleEndian(number, high ?? 0);
            hash.AppendData(number);
        }

        var heads = new List<DagSqlTarget>();
        await using (var command = target.Command($"""
            select run_id,version,checkpoint_sha256 from {target.Prefix}dag_runs order by creation_sequence
            """))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var run = reader.GetGuid(0);
                if (run == Guid.Empty || !trustedHeads.TryGetValue(run, out var version) ||
                    version != reader.GetInt64(1) || version is < 1 or > DagRunHistoryVerifier.MaximumEvents)
                    throw new InvalidDataException("DAG history differs from the independent head inventory.");
                heads.Add(new(store, run, version, reader.GetString(2)));
            }
        }
        if (trustedHeads.Count != heads.Count)
            throw new InvalidDataException("A trusted DAG run is missing.");

        // Ready notifications may have been coalesced or retired. Preserve all remaining
        // obligations, including attempt numbers and exact payloads, in their retained order.
        await using (var command = target.Command($"""
            select payload_json from {target.Prefix}orcacore_workflow_records where family='outbox' order by ordinal
            """))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            foreach (var row in expected.Outbox)
            {
                var write = row.Write;
                // Draining the subscriptions must also have drained their outbox slots.
                // Check the coordinates even on a row whose kind or owner was corrupted.
                var dagKind = write.Kind is "dag-run-ready-v1" or "dag-child-start-v1" or "dag-child-join-v1" or "dag-child-cancel-v1";
                if (write.DagRunSubscriptionId.HasValue || row.ObserverVersion.HasValue ||
                    dagKind != write.DagRunOwner.HasValue ||
                    write.DagRunOwner is { } owner && !trustedHeads.ContainsKey(owner))
                    throw new InvalidDataException("Unowned DAG duty.");
                var payload = WorkflowRecord.Json(row);
                if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetString(0) != payload)
                    throw new InvalidDataException("DAG outbox evidence changed.");
                if (write.DagRunOwner.HasValue) hash.AppendData(SHA256.HashData(Encoding.Unicode.GetBytes(payload)));
            }
            if (await reader.ReadAsync(token).ConfigureAwait(false))
                throw new InvalidDataException("Unexpected outbox evidence.");
        }

        foreach (var head in heads)
        {
            var proof = await DagRunSqlStore.VerifyImportedDagAsync(target, head, token).ConfigureAwait(false);
            hash.AppendData(proof);
        }
        return hash.GetHashAndReset();
    }

    private static async Task<Guid> RequireTargetAsync(OfflineStore source, OfflineStore target, bool copying,
        CancellationToken token)
    {
        if (source.Transaction.IsolationLevel != IsolationLevel.Serializable ||
            target.Transaction.IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("DAG conversion requires serializable transactions.");
        await using var original = source.Command(
            $"select incarnation from {source.Prefix}orcacore_execution_store where singleton=1 and protocol=2");
        if (await original.ExecuteScalarAsync(token).ConfigureAwait(false) is not Guid old || old == Guid.Empty)
            throw new InvalidDataException("Missing DAG source incarnation.");
        await using var command = target.Command($"""
            select a.incarnation from {target.Prefix}orcacore_activation a with (holdlock)
            join {target.Prefix}orcacore_execution_store s on s.singleton=a.singleton and s.incarnation=a.incarnation
            where s.protocol=2 and a.source_incarnation=@old and a.incarnation<>@old
              and a.target_object=object_id(@marker,'U')
              and convert(varbinary(256),a.target_database)=convert(varbinary(256),db_name())
              and convert(varbinary(256),a.target_schema)=convert(varbinary(256),object_schema_name(a.target_object))
              and a.journal_digest=0x{SqlServerActivation.JournalDigest} and a.shape_digest=0x{SqlServerActivation.ShapeDigest}
              and (a.seal is null or (@copy=0 and a.seal={SqlServerActivation.Seal}))
            """);
        command.Parameters.AddWithValue("@old", old);
        command.Parameters.AddWithValue("@copy", copying);
        command.Parameters.AddWithValue("@marker", target.Prefix + "orcacore_activation");
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is Guid fresh && fresh != Guid.Empty
            ? fresh : throw new InvalidDataException("Unbound DAG conversion target.");
    }

    // Neither leases nor observer registrations carry a store incarnation. Wall-clock expiry
    // alone cannot fence a predecessor participant after a clock rollback. Require drainage.
    private static async Task RequireDrainedAsync(OfflineStore store, CancellationToken token)
    {
        await using var command = store.Command($"""
            select top (1) 1 from {store.Prefix}dag_runs
            where owner_id is not null or lease_request_id is not null or owner_fence=9223372036854775807
            union all select top (1) 1 from {store.Prefix}dag_run_lease_requests
            where state<>'Consumed' or lease_expires_at is not null or queue_sequence<=0
               or (granted_token is null and (granted_at is not null or hard_deadline is not null or append_committed=1))
               or (granted_token is not null and (granted_at is null or hard_deadline is null
                   or hard_deadline<>dateadd(second,15,granted_at)))
            union all select top (1) 1 from {store.Prefix}dag_run_subscriptions
            """);
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not null)
            throw new InvalidDataException("Unresolved DAG lease, request, or observer handle.");
    }
}
