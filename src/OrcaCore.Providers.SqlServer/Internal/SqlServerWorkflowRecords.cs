using System.Data;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;
using static OrcaCore.Providers.SqlServer.Internal.WorkflowRecord;

namespace OrcaCore.Providers.SqlServer.Internal;

// One instance per SQL transaction. Keep the original revisions until the change set is written.
internal sealed partial class SqlServerWorkflowRecords(SqlConnection connection, SqlTransaction transaction, string prefix)
{
    private readonly OrderedKeys ordered = new();
    private readonly Dictionary<(string Family, string Key), (WorkflowRecord Record, long Revision)> original = [];
    private readonly Dictionary<Guid, long> heads = [];
    private readonly List<WorkflowStreamState> streams = [];
    private readonly List<Guid> repairOwners = [];
    private DateTimeOffset? latestExpiry;
    private long highWater;
    private bool counterLoaded;
    private bool distributedAdmission;

    internal const string Active = "family not in ('dispatch','projection','history')";

    internal SqlCommand Command(string sql) => new(sql, connection, transaction) { CommandTimeout = 5 };

    internal static async Task<StateSnapshot> ReadAllAsync(SqlConnection connection, SqlTransaction transaction,
        string prefix, CancellationToken token)
    {
        var records = new SqlServerWorkflowRecords(connection, transaction, prefix);
        await records.LoadAsync("1=1", token).ConfigureAwait(false);
        await records.LoadCounterAsync(token).ConfigureAwait(false);
        await records.LoadHeadsAsync(token, includeEvents: true).ConfigureAwait(false);
        return records.Snapshot();
    }

    internal StateSnapshot Snapshot() =>
        Decode(original.Values.Select(v => v.Record).ToArray(), highWater, ordered, streams);

    internal SqlServerWorkflowStateEngine Open(TimeProvider time)
    {
        var engine = new SqlServerWorkflowStateEngine(Snapshot(), time) { Versions = heads, LatestSiblingExpiry = latestExpiry };
        engine.MissingActivations.AddRange(repairOwners);
        return engine;
    }

    // Hand off only materialized values. No reader, transaction or connection
    // escapes the statistics snapshot's exclusive store reservation.
    internal sealed record StatisticsRows(WorkflowRecord[] Rows, IReadOnlyList<WorkflowStreamState> Streams,
        IReadOnlyDictionary<Guid, long> Heads)
    {
        internal SqlServerWorkflowStateEngine Open(TimeProvider time) =>
            new(Decode(Rows, 0, new OrderedKeys(), Streams), time) { Versions = Heads };
    }

    internal StatisticsRows DetachStatistics() =>
        new(original.Values.Select(v => v.Record).ToArray(), streams, heads);

    internal async Task LoadCounterAsync(CancellationToken token)
    {
        await using var command = Command($"select high_water from {prefix}orcacore_acceptance where singleton=1");
        highWater = await command.ExecuteScalarAsync(token).ConfigureAwait(false) is long value
            ? value : throw new InvalidDataException("Missing acceptance high-water mark.");
        counterLoaded = true;
    }

    internal async Task LoadHeadsAsync(CancellationToken token, Guid? id = null,
        bool includeEvents = false, bool firstOnly = false)
    {
        var where = id is null ? "" : " where instance_id=@id";
        var sql = $"select instance_id,stream_version from {prefix}orcacore_stream_heads{where};";
        if (includeEvents)
            sql += $"select instance_id,stream_version,event_type,payload from {prefix}orcacore_stream_events{where}" +
                (firstOnly ? " and stream_version=1" : "") + " order by instance_id,stream_version;";
        if (!includeEvents && id.HasValue)
            sql += $"select top (1) stream_version from {prefix}orcacore_stream_events where instance_id=@id order by stream_version desc;";
        await using var command = Command(sql);
        if (id.HasValue) command.Parameters.AddWithValue("@id", id.Value);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            heads.Add(reader.GetGuid(0), reader.GetInt64(1));
        var facts = new Dictionary<Guid, List<PersistedWorkflowEvent>>();
        if (includeEvents && await reader.NextResultAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var key = reader.GetGuid(0);
                if (!facts.TryGetValue(key, out var events)) facts.Add(key, events = []);
                if (reader.GetInt64(1) != events.Count + 1L || !heads.ContainsKey(key))
                    throw new InvalidDataException("Workflow event sequence is not contiguous.");
                events.Add(new(reader.GetString(2), reader.GetString(3)));
            }
        }
        if (!includeEvents && id.HasValue)
        {
            if (!await reader.NextResultAsync(token).ConfigureAwait(false))
                throw new InvalidDataException("Missing event position.");
            var tip = await reader.ReadAsync(token).ConfigureAwait(false) ? reader.GetInt64(0) : 0;
            if (tip != heads.GetValueOrDefault(id.Value))
                throw new InvalidDataException("Workflow event position differs from its durable head.");
        }
        foreach (var (key, version) in heads)
        {
            var events = facts.GetValueOrDefault(key) ?? [];
            if (includeEvents && events.Count != (firstOnly ? Math.Min(version, 1) : version))
                throw new InvalidDataException("Workflow event count differs from its durable head.");
            streams.Add(new(InstanceId.Parse(key.ToString()), events));
        }
    }

    internal async Task LoadMaintenanceAsync(Guid instance, CancellationToken token)
    {
        await LoadHeadsAsync(token, instance).ConfigureAwait(false);
        await LoadAsync($"""
            (instance_id=@id and family in ('timer','inbox','target','outbox','projection','checkpoint','summary'))
            or (family='episode' and (instance_id=@id or try_convert(uniqueidentifier,json_value(payload_json,'$.producer'))=@id
                or try_convert(uniqueidentifier,json_value(payload_json,'$.target'))=@id))
            or (family in ('inbox','target','summary','checkpoint','projection')
                and try_convert(uniqueidentifier,json_value(payload_json,'$.instanceId'))=@id)
            or (family='timer' and try_convert(uniqueidentifier,json_value(payload_json,'$.request.instanceId'))=@id)
            or (family='history' and record_id in (select record_id from {prefix}orcacore_workflow_records
                where family='projection' and instance_id=@id and record_id is not null))
            """, token, new SqlParameter("@id", instance)).ConfigureAwait(false);
    }

    private const string Columns = """
        r.family,r.key_text,r.payload_json,r.instance_id,r.record_id,r.state,r.lane,r.due_at,r.claimed_until,
        r.worker_turn,r.generation,r.attempt,r.timer_attempt,r.recipient_id,r.subscription_id,r.worker_instance,
        r.writer_key,r.destination,convert(varchar(64),r.route_digest,2),convert(varchar(64),r.start_digest,2),
        r.acceptance,r.revision,convert(varchar(64),r.key_digest,2)
        """;

    // Acknowledge and coalesce the same notice under the same key. Discover through a
    // covering index first, then read the actual rows after reservation. Check the original
    // coordinates before destructive pruning even if the typed recipient has drifted.
    internal async Task LoadObserversAsync(Guid run, CancellationToken token, Guid? subscription = null)
    {
        await using var discover = Command($"""
            select convert(varchar(64),key_digest,2) from {prefix}orcacore_workflow_records
            with(index(ix_orcacore_records_recipient),readcommittedlock)
            where family='outbox' and recipient_id is not null and (instance_id=@run or subscription_id=@sub)
            order by key_digest
            """);
        discover.Parameters.AddWithValue("@run", run);
        discover.Parameters.Add(new SqlParameter("@sub", SqlDbType.UniqueIdentifier) { Value = (object?)subscription ?? DBNull.Value });
        var identities = new List<string>();
        await using (var reader = await discover.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false)) identities.Add(reader.GetString(0));
        foreach (var key in identities)
            await SqlServerTransactionLocks.ReserveAsync(connection, transaction, prefix + "orcacore_execution_store",
                "outbox", key, token).ConfigureAwait(false);
        await QueryAsync($"""
            select {Columns} from {prefix}orcacore_workflow_records r with (updlock)
            where r.family='outbox' and (r.instance_id=@run or r.subscription_id=@sub)
            order by r.ordinal
            """, token, new SqlParameter("@run", run),
                new SqlParameter("@sub", SqlDbType.UniqueIdentifier) { Value = (object?)subscription ?? DBNull.Value })
            .ConfigureAwait(false);
    }

    internal Task LoadAsync(string predicate, CancellationToken token, params SqlParameter[] parameters) =>
        QueryAsync($"select {Columns} from {prefix}orcacore_workflow_records r where {predicate} order by r.ordinal",
            token, parameters);

    private async Task QueryAsync(string sql, CancellationToken token, params SqlParameter[] parameters)
    {
        await using var command = Command(sql);
        command.Parameters.AddRange(parameters);
        await ReadRowsAsync(command, token).ConfigureAwait(false);
    }

    private async Task ReadRowsAsync(SqlCommand command, CancellationToken token, bool includeRepair = false)
    {
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            T? Value<T>(int index) where T : struct => reader.IsDBNull(index) ? null : reader.GetFieldValue<T>(index);
            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            var row = new WorkflowRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                Value<Guid>(3), Value<Guid>(4), Value<int>(5), Text(6), Value<DateTimeOffset>(7),
                Value<DateTimeOffset>(8), Value<long>(9), Value<long>(10), Value<int>(11), Value<Guid>(12),
                Value<Guid>(13), Value<Guid>(14), Value<Guid>(15), Text(16), Text(17), Text(18), Text(19),
                Value<long>(20));
            if (Digest(row.Key) != reader.GetString(22))
                throw new InvalidDataException("Workflow record key does not match the stored digest.");
            var key = (row.Family, row.Key);
            var pair = (row, reader.GetInt64(21));
            if (!original.TryAdd(key, pair) && original[key] != pair)
                throw new DBConcurrencyException("Workflow records changed during discovery.");
        }
        if (includeRepair && await reader.NextResultAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false)) repairOwners.Add(reader.GetGuid(0));
    }

    internal static SqlParameter TextParameter(string name, string text) =>
        new(name, SqlDbType.NVarChar, -1) { Value = text };

    internal Task KeysAsync(IEnumerable<(string Family, string Key)> keys, CancellationToken token, bool forUpdate = false) =>
        QueryKeysAsync(keys, token, forUpdate, "order by r.ordinal");

    private async Task QueryKeysAsync(IEnumerable<(string Family, string Key)> keys, CancellationToken token,
        bool forUpdate, string suffix, params SqlParameter[] parameters)
    {
        var requested = new Dictionary<(string Family, string Hash), string>();
        foreach (var (family, key) in keys.Distinct())
            if (!requested.TryAdd((family, Digest(key)), key))
                throw new InvalidDataException("Workflow key digest collision.");
        if (requested.Count == 0) return;
        await QueryAsync($"""
            select {Columns}
            from openjson(@keys) with (family varchar(20) '$.family', digest varchar(64) '$.hash') k
            join {prefix}orcacore_workflow_records r with (forceseek{(forUpdate ? ",updlock" : "")})
              on r.family=k.family collate Latin1_General_100_BIN2 and r.key_digest=convert(binary(32),k.digest,2)
            {suffix} option (force order,loop join)
            """, token, [TextParameter("@keys", Json(requested.Keys.Select(k => new { k.Family, k.Hash }))),
                .. parameters]).ConfigureAwait(false);
        foreach (var (family, key) in original.Keys)
            if (requested.TryGetValue((family, Digest(key)), out var exact) && key != exact)
                throw new InvalidDataException("Workflow key digest collision.");
    }

    internal async Task LoadAppendAsync(ProviderCommitBatch batch, Func<SqlConnection, SqlTransaction, Guid[]?, Task> lockAuthority,
        CancellationToken token)
    {
        var discovery = new SqlServerWorkflowRecords(connection, transaction, prefix);
        var witnesses = await discovery.ReserveAppendAsync(batch, token).ConfigureAwait(false);
        distributedAdmission = batch.Ordinary is { Policy.Local: false };
        await lockAuthority(connection, transaction, witnesses).ConfigureAwait(false);
        await DiscoverAppendAsync(batch, token).ConfigureAwait(false);
        if (original.Count != discovery.original.Count ||
            original.Any(row => !discovery.original.TryGetValue(row.Key, out var prior) || prior != row.Value))
            throw new RoutingChangedException();
        var remaining = AppendKeys(batch).Where(k => k.Family is "checkpoint" or "start" or "intent" or "outbox" or "timer");
        await KeysAsync(remaining.Concat(AppendRoutes(batch).Select(key => ("route", key))), token).ConfigureAwait(false);
        if (CreatesDelivery(batch)) await LoadCounterAsync(token).ConfigureAwait(false);
        await LoadHeadsAsync(token, batch.StreamId.InstanceId.Value).ConfigureAwait(false);
    }

    internal static IEnumerable<(string Family, string Key)> AppendKeys(ProviderCommitBatch batch)
    {
        var instance = batch.StreamId.InstanceId.Value;
        foreach (var family in new[] { "summary", "checkpoint", "subscription" })
            yield return (family, instance.ToString("D"));
        foreach (var start in batch.StartIdempotencyOperations)
        {
            yield return ("start", start.IdempotencyKey);
            yield return ("intent", start.IdempotencyKey);
        }
        foreach (var operation in batch.InboxOperations)
        {
            yield return ("inbox", operation.EventId.Value);
            if (operation.TargetInstanceId is { } target)
                yield return ("target", Target(operation.EventId.Value, target.Value));
        }
        foreach (var route in batch.InboxRouteMutations) yield return ("route", Json(route.Route));
        foreach (var item in batch.OutboxRecords) yield return ("outbox", item.OutboxRecordId.Value.ToString("D"));
        foreach (var timer in batch.TimerSchedules) yield return ("timer", timer.TimerId.Value.ToString("D"));
    }
}
