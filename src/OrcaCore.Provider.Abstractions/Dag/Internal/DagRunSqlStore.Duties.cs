using System.Data.Common;
using System.Text.Json;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Serialization;
using DurableWorkflowEvent = OrcaCore.Abstractions.Durable.WorkflowEvent;
#if ORCACORE_POSTGRESQL_DAG_STORE
using Npgsql;
using OrcaCore.Providers.PostgreSql;
#else
using Microsoft.Data.SqlClient;
using OrcaCore.Providers.SqlServer.Internal;
#endif

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal sealed partial class DagRunSqlStore
{
    private async Task<bool> NoLiveTurnAsync(DbConnection connection, DbTransaction transaction, DateTimeOffset now,
        CancellationToken token)
    {
        await using var command = Command(connection, transaction,
            $"select 1 from {Table("dag_runs")} where lease_expires_at>@now " +
            $"union all select 1 from {Table("dag_run_lease_requests")} " +
            "where state='Granted' and (lease_expires_at is null or lease_expires_at>@now)", ("now", now));
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is null;
    }

    private async Task<bool> CheckDutiesAsync(DbConnection connection, DbTransaction transaction, DagRunSnapshotV1 run,
        Guid incarnation, DateTimeOffset now, CancellationToken token)
    {
        if (!await CheckLeaseHistoryAsync(connection, transaction, run, token).ConfigureAwait(false)) return false;
        var ids = run.Nodes.Select(n => DagRunStateReducer.ChildId(run.RunId, n.Ordinal)).ToHashSet();
        await using (var conflicts = Command(connection, transaction,
            $"select child_id from {Table("dag_run_nodes")} where run_id<>@runId and child_id is not null " +
            $"union all select run_id from {Table("dag_runs")}", ("runId", run.RunId)))
        await using (var reader = await conflicts.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                if (ids.Contains(reader.GetGuid(0))) return false;
        }

        var children = new Dictionary<Guid, DagChildEvidence>();
        var duties = new List<DagDuty>();
        if (!await ReadDutiesAsync(connection, transaction, run.RunId, ids, children, duties, now, token)
                .ConfigureAwait(false)) return false;
        var missing = children.Keys.ToHashSet();
        await using (var command = Command(connection, transaction,
            $"select instance_id,payload from {Table("orcacore_instance_authority")}"))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var id = reader.GetGuid(0);
                if (reader.IsDBNull(1)) return false;
                var row = JsonSerializer.Deserialize(reader.GetString(1), InstanceAuthorityJson.Default.InstanceAuthority);
                if (row is null || row.Instance != id || row.Store != incarnation ||
                    row.Current is not null && row.Until > now || row.IsActive(now)) return false;
                if (!ids.Contains(id)) continue;
                if (row.Purged || row.Reserved || row.Current is not null || row.Activity.Values.Any(a => a.Returned is null) ||
                    !children.TryGetValue(id, out var child) ||
                    row.ProtectedHead is { } position &&
                    (child.Checkpoint is null || !position.Matches(child.Checkpoint))) return false;
                missing.Remove(id);
            }
        }

        return missing.Count == 0 && DagRunRepairRules.Consistent(run, duties, children);
    }

    private async Task<bool> CheckLeaseHistoryAsync(DbConnection connection, DbTransaction transaction,
        DagRunSnapshotV1 run, CancellationToken token)
    {
        // Every granted turn increments the fence once. Each operation except creation must have
        // consumed one such grant, including operations with a second terminal record.
        await using var command = Command(connection, transaction,
            $"select owner_fence,lease_request_id,owner_id,lease_expires_at," +
            $"(select count(*) from {Table("dag_run_operations")} where run_id=@runId) " +
            $"from {Table("dag_runs")} where run_id=@runId;" +
            $"select request_id,owner_id,state,granted_token,append_committed,lease_expires_at " +
            $"from {Table("dag_run_lease_requests")} where run_id=@runId;" +
            $"select subscription_id,recipient_host_id,after_version from {Table("dag_run_subscriptions")} " +
            "where run_id=@runId", ("runId", run.RunId));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return false;
        var fence = reader.GetInt64(0);
        var active = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
        var owner = reader.IsDBNull(2) ? (Guid?)null : reader.GetGuid(2);
        var expires = NullableTimestamp(reader, 3);
        var operations = Convert.ToInt64(reader.GetValue(4), System.Globalization.CultureInfo.InvariantCulture);
        if (!await reader.NextResultAsync(token).ConfigureAwait(false)) return false;
        var grants = new HashSet<long>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            if (reader.GetGuid(0) == Guid.Empty || reader.GetGuid(1) == Guid.Empty) return false;
            var granted = reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3);
            if (granted is { } value && (value < 1 || value > fence || !grants.Add(value))) return false;
            if (reader.GetBoolean(4))
            {
                if (granted is null) return false;
                operations--;
            }

            if (reader.GetString(2) != DagRunStoreRules.Granted) continue;
            if (active != reader.GetGuid(0) || owner != reader.GetGuid(1) || granted != fence ||
                expires != NullableTimestamp(reader, 5)) return false;
            active = null;
        }

        if (active is not null || operations != 1 || grants.Count != fence ||
            !await reader.NextResultAsync(token).ConfigureAwait(false)) return false;
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            if (reader.GetGuid(0) == Guid.Empty || reader.GetGuid(1) == Guid.Empty ||
                reader.GetInt64(2) > run.StreamVersion.Value) return false;
        return true;
    }

    private async Task<bool> ReadDutiesAsync(DbConnection connection, DbTransaction transaction, Guid run,
        HashSet<Guid> ids, Dictionary<Guid, DagChildEvidence> children, List<DagDuty> duties,
        DateTimeOffset now, CancellationToken token)
    {
#if ORCACORE_POSTGRESQL_DAG_STORE
        await using (var command = Command(connection, transaction,
            $"select outbox_record_id,kind,instance_id,payload,state,recipient_host_id,dag_run_subscription_id " +
            $"from {Table("orcacore_outbox")} where dag_run_owner=@id or (state='Claimed' and claimed_until>@now)",
            ("id", run), ("now", now)))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (reader.GetString(4) == "Claimed") return false;
                duties.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2),
                    reader.GetFieldValue<byte[]>(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetGuid(6)));
            }
        }

        var keys = ids.ToArray();
        await using (var command = Command(connection, transaction,
            $"select 1 from {Table("orcacore_start_idempotency")} where instance_id=any(@ids) " +
            $"union all select 1 from {Table("orcacore_pending_start_intents")} where instance_id=any(@ids) " +
            $"union all select 1 from {Table("orcacore_timers")} where claimed_until>@now",
            ("ids", keys), ("now", now)))
        {
            if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not null) return false;
        }

        var events = new Dictionary<Guid, List<DurableWorkflowEvent>>();
        await using (var command = Command(connection, transaction,
            $"select stream_id,version,event_type,payload,event_id from {Table("orcacore_events")} " +
            "where stream_id=any(@ids) order by stream_id,version", ("ids", keys)))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                var id = reader.GetGuid(0);
                if (!events.TryGetValue(id, out var stream)) events.Add(id, stream = []);
                var item = WorkflowEventCodec.Deserialize(reader.GetString(2), reader.GetString(3));
                if (reader.GetInt64(1) != stream.Count + 1L || item.EventId.ToString() != reader.GetString(4))
                    return false;
                stream.Add(item);
            }
        }

        await using (var command = Command(connection, transaction,
            $"select instance_id,stream_version from {Table("orcacore_stream_heads")} where instance_id=any(@ids)",
            ("ids", keys)))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var id = reader.GetGuid(0);
                if (!events.Remove(id, out var stream) || reader.GetInt64(1) != stream.Count) return false;
                children.Add(id, new(stream, null));
            }
        }
        if (events.Count != 0) return false;
        var summaries = children.Keys.ToHashSet();
        await using (var command = Command(connection, transaction,
            $"select instance_id,parent_instance_id,root_instance_id from {Table("orcacore_instance_projections")} " +
            "where instance_id=any(@ids) or parent_instance_id=@run", ("ids", keys), ("run", run)))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                if (!summaries.Remove(reader.GetGuid(0)) || reader.IsDBNull(1) || reader.GetGuid(1) != run ||
                    reader.IsDBNull(2) || reader.GetGuid(2) != run) return false;
        }
        if (summaries.Count != 0) return false;
        await using (var command = Command(connection, transaction, PostgreSqlWorkflowStore.CheckpointColumns +
            $", instance_id from {Table("orcacore_checkpoints")} where instance_id=any(@ids) or parent_instance_id=@run",
            ("ids", keys), ("run", run)))
        await using (var reader = (NpgsqlDataReader)await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var id = reader.GetGuid(13);
                if (!children.TryGetValue(id, out var stream)) return false;
                children[id] = stream with
                {
                    Checkpoint = PostgreSqlWorkflowStore.ReadCheckpoint(reader, InstanceId.Parse(id.ToString("D")))
                };
            }
        }
#else
        // Check every timer and outbox claim, even on unrelated streams, before permitting an
        // offline replacement. Decode rederives key, run, recipient and attempt coordinates from
        // the payload. Filtering on unverified columns could hide the very duty under repair.
        var records = new SqlServerWorkflowRecords((SqlConnection)connection, (SqlTransaction)transaction, tablePrefix);
        await records.LoadAsync("family in ('outbox','timer','start','intent','checkpoint','summary')", token)
            .ConfigureAwait(false);
        await records.LoadHeadsAsync(token, includeEvents: true).ConfigureAwait(false);
        var view = records.Snapshot();
        if (view.StartIdempotency.Any(entry => ids.Contains(entry.InstanceId.Value)) ||
            view.StartIntents.Any(entry => entry.InstanceId is { } id && ids.Contains(id.Value)) ||
            view.Timers.Any(t => t.ClaimedUntil > now)) return false;

        var observers = new Dictionary<Guid, Guid>();
        await using (var command = Command(connection, transaction,
            $"select subscription_id,recipient_host_id from {Table("dag_run_subscriptions")} where run_id=@run",
            ("run", run)))
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                observers.Add(reader.GetGuid(0), reader.GetGuid(1));
        }
        foreach (var item in view.Outbox)
        {
            // Late settlement retires the lease by clearing the expiry while retaining the attempt.
            // DagRunRepairRules.Consistent still rejects Claimed duties for the selected run.
            if (item.State == OutboxRecordState.Claimed && item.ClaimedUntil > now) return false;
            var write = item.Write;
            if (write.DagRunOwner != run)
            {
                if (item.InstanceId.Value == run ||
                    write.Kind == "dag-child-join-v1" && ids.Contains(item.InstanceId.Value)) return false;
                continue;
            }
            if (write.DagRunSubscriptionId is { } subscription)
            {
                if (!observers.TryGetValue(subscription, out var recipient) || recipient != write.RecipientHostId)
                    return false;
                using var notice = JsonDocument.Parse(write.Payload);
                if (item.ObserverVersion != notice.RootElement.GetProperty("version").GetInt64()) return false;
            }
            else if (item.ObserverVersion.HasValue) return false;
            duties.Add(new(write.OutboxRecordId.Value, write.Kind, item.InstanceId.Value, write.Payload,
                item.State.ToString(), write.RecipientHostId, write.DagRunSubscriptionId));
        }

        var checkpoints = view.Checkpoints.Where(c => ids.Contains(c.InstanceId.Value) || c.ParentInstanceId?.Value == run)
            .ToDictionary(c => c.InstanceId.Value);
        foreach (var stream in view.Streams.Where(s => ids.Contains(s.InstanceId.Value)))
        {
            token.ThrowIfCancellationRequested();
            checkpoints.Remove(stream.InstanceId.Value, out var checkpoint);
            children.Add(stream.InstanceId.Value, new(stream.Events.Select(e => e.Restore()).ToArray(), checkpoint));
        }

        if (checkpoints.Count != 0) return false;
        var summaries = children.Keys.ToHashSet();
        foreach (var summary in view.Summaries.Where(s => ids.Contains(s.InstanceId.Value) || s.ParentInstanceId?.Value == run))
            if (!summaries.Remove(summary.InstanceId.Value) || summary.ParentInstanceId?.Value != run ||
                summary.RootInstanceId?.Value != run) return false;
        if (summaries.Count != 0) return false;
#endif
        return true;
    }
}
