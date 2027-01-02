using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Serialization;

namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore : IWorkerInboxSelection, IWorkerRecoverySelection, IWorkerBacklog
{
    // An indexed activation can still come from another stream or a prior store.
    // Bind it to the selected authority and the incarnation pinned by VerifyWorkerAsync.
    private const string CanExecuteSql = """
        a.worker_execution = any(@executions)
        and a.worker_readers <@ to_jsonb(@readers)
        and (@partition is null or a.worker_partition is null or a.worker_partition = @partition)
        and a.payload::jsonb @> jsonb_build_object('Instance', a.instance_id, 'Store', @incarnation)
        """;

    private const string RequestedDefinitionSql =
        "(replace(route_definition_id::text, '-', '') || '/' || route_definition_version::text)";

    private static void AddExecutorParameters(NpgsqlCommand command, WorkerCapabilities capabilities)
    {
        command.Parameters.AddWithValue("incarnation", capabilities.Incarnation);
        command.Parameters.AddWithValue("executions", capabilities.Executions.ToArray());
        command.Parameters.AddWithValue("readers", capabilities.Readers.ToArray());
        command.Parameters.Add("partition", NpgsqlDbType.Text).Value = (object?)capabilities.Partition ?? DBNull.Value;
    }

    private static async Task VerifyWorkerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        WorkerCapabilities capabilities, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "select incarnation from orcacore_execution_store where protocol=2 for share", connection, transaction);
        var current = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        capabilities.EnsureIncarnation(current is Guid id ? id : Guid.Empty);
    }

    public Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities,
        long after, int limit, DateTimeOffset? retryAt, CancellationToken token) =>
        ListInboxPageAsync(capabilities, after, limit, retryAt, token);

    private async Task<IReadOnlyList<InboxRecord>> ListInboxPageAsync(WorkerCapabilities? capabilities,
        long after, int limit, DateTimeOffset? retryAt, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var retry = retryAt.HasValue ? "and handoff_failure_count > 0 and handoff_retry_not_before <= @eligible_at" : "";
        var order = retryAt.HasValue ? "handoff_retry_not_before," : "";
        // Separate the two predicates to allow a seek into the requested versions.
        // Once attached to an instance the delivery is an independently authorized byte-only match.
        var pending = capabilities is null ? "" : $"""
                  and (route_kind is distinct from '{InboxRouteKinds.StartOrDeliver}' or instance_id is not null)
                union all
                select event_id, instance_id, handoff_retry_not_before, acceptance_sequence
                from orcacore_inbox
                where state = @state and acceptance_sequence > @after {retry}
                  and route_kind = '{InboxRouteKinds.StartOrDeliver}' and instance_id is null
                  and {RequestedDefinitionSql} = any(@definitions)
            """;
        var identities = new List<InboxRecordIdentity>();
        await using (var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false))
        {
            if (capabilities is not null)
                await VerifyWorkerAsync(connection, transaction, capabilities, token).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                $"""
                select event_id, instance_id from (
                    select event_id, instance_id, handoff_retry_not_before, acceptance_sequence
                    from orcacore_inbox
                    where state = @state and acceptance_sequence > @after {retry}
                      and route_kind is distinct from @fanout
                      and (route_kind is distinct from 'subscriptions' or route_definition_id is not null)
                    {pending}
                    union all
                    select event_id, instance_id, handoff_retry_not_before, acceptance_sequence
                    from orcacore_inbox_fanout_targets
                    where state = @state and acceptance_sequence > @after {retry}
                ) received
                order by {order} acceptance_sequence, event_id, instance_id
                limit @limit
                """, connection, transaction);
            command.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
            command.Parameters.AddWithValue("fanout", InboxRouteKinds.DefinitionFanout);
            command.Parameters.AddWithValue("after", retryAt.HasValue ? 0 : after);
            command.Parameters.AddWithValue("limit", limit);
            if (capabilities is not null)
                command.Parameters.AddWithValue("definitions", capabilities.Definitions.ToArray());
            if (retryAt is { } due) command.Parameters.AddWithValue("eligible_at", due);
            await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    identities.Add(new InboxRecordIdentity(EventId.Create(reader.GetString(0)),
                        reader.IsDBNull(1) ? null : InstanceId.Parse(reader.GetGuid(1).ToString())));
            await transaction.CommitAsync(token).ConfigureAwait(false);
        }

        var records = new List<InboxRecord>(identities.Count);
        foreach (var identity in identities)
        {
            var record = identity.TargetInstanceId is null
                ? await GetByEventIdAsync(identity.EventId, token).ConfigureAwait(false)
                : await GetAsync(identity.TargetInstanceId, identity.EventId, token).ConfigureAwait(false);
            if (record.HasValue && record.Value.State == InboxRecordState.Received)
                records.Add(record.Value);
        }
        return records;
    }

    public async ValueTask<IReadOnlyList<Guid>> DiscoverEligibleAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token, Guid? after = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        await VerifyWorkerAsync(connection, transaction, capabilities, token).ConfigureAwait(false);
        await RepairWorkerActivationsAsync(connection, transaction, token).ConfigureAwait(false);
        var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        await Authority.ReconcileDueAsync(connection, transaction, now, after, limit, token).ConfigureAwait(false);
        // Mirror CanRecover. Missing business capability must never hide a deadline,
        // cancellation or outstanding activity whose disposition is still unknown.
        // PostgreSQL can reorder AND predicates. Gate the JSON checks with
        // CASE so completed history never pays for activity expansion.
        await using var command = new NpgsqlCommand(
            $"""
            select a.instance_id from orcacore_instance_authority a
            where a.instance_id > @after
              and (@partition is null or a.worker_partition is null or a.worker_partition = @partition)
              and case when a.recover_at <= @now or exists (select 1 from orcacore_ordinary_waits w
                  where w.instance_id=a.instance_id and w.due_at<=@now)
              then (a.worker_execution is null
                or a.payload::jsonb ->> 'Control' <> '0'
                or (a.payload::jsonb ->> 'CleanupPending')::boolean
                or jsonb_array_length(a.payload::jsonb -> 'PendingConfirmations') > 0
                or (a.worker_execution = any(@settlements) and exists (
                    select 1 from jsonb_each(a.payload::jsonb -> 'Settlements') duty
                    where (duty.value ->> 'Due')::timestamptz <= @now))
                or exists (select 1 from jsonb_each(a.payload::jsonb -> 'Activity') e
                    where not coalesce((e.value ->> 'Residual')::boolean, false)
                      and e.value ->> 'Returned' is null)
                or (a.payload::jsonb ->> 'WorkflowDeadline')::timestamptz <= @now
                or ({CanExecuteSql}))
              else false end
            order by a.instance_id limit @limit for update of a skip locked
            """, connection, transaction);
        AddExecutorParameters(command, capabilities);
        command.Parameters.AddWithValue("settlements", capabilities.SettlementOnlyExecutions?.ToArray() ?? []);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("after", after ?? Guid.Empty);
        command.Parameters.AddWithValue("limit", limit);
        var instances = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false)) instances.Add(reader.GetGuid(0));
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return instances;
    }

    private readonly Lock repairGate = new();
    private Guid repairCursor;

    // Repair from protocol metadata only. An unreadable checkpoint must not
    // silently downgrade to a start without its live reader requirements.
    private async Task RepairWorkerActivationsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken token)
    {
        const int page = 8;
        Guid after;
        lock (repairGate) after = repairCursor;
        await using var command = new NpgsqlCommand(
            $"""
            select a.instance_id, c.content_type, c.payload, e.payload
            from orcacore_instance_authority a
            left join orcacore_checkpoints c on c.instance_id = a.instance_id
            left join orcacore_events e on c.instance_id is null and e.stream_id = a.instance_id
                                        and e.version = 1 and e.event_type = 'WorkflowStartedEvent'
            where a.worker_execution is null and a.instance_id > @after
              and (a.recover_at is not null or exists (
                  select 1 from orcacore_outbox o where o.instance_id = a.instance_id and o.kind = '{OutboxKinds.Continue}'
                  and o.state in ('Pending','Claimed','Retryable')))
            order by a.instance_id limit @page for update of a skip locked
            """, connection, transaction);
        command.Parameters.AddWithValue("page", page);
        command.Parameters.AddWithValue("after", after);
        var repairs = new List<(Guid Instance, WorkerActivation Activation)>();
        var next = Guid.Empty;
        var scanned = 0;
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                scanned++;
                next = reader.GetGuid(0);
                if (ReadActivation(reader, next) is { } activation) repairs.Add((next, activation));
            }
        }
        foreach (var (instance, activation) in repairs)
        {
            var (row, _) = await Authority.LockAsync(connection, transaction, instance, token).ConfigureAwait(false);
            if (row.Purged || row.Activation is not null) continue;
            row.Activation = activation;
            await Authority.SaveAsync(connection, transaction, row, token).ConfigureAwait(false);
        }
        lock (repairGate)
            if (repairCursor == after) repairCursor = scanned == page ? next : Guid.Empty;
    }

    private static WorkerActivation? ReadActivation(NpgsqlDataReader reader, Guid instance)
    {
        try
        {
            if (!reader.IsDBNull(1))
            {
                if (reader.GetString(1) != DurableExecutionEnvelopeV2.ContentType) return null;
                var envelope = DurableExecutionEnvelopeV2.Deserialize(reader.GetFieldValue<byte[]>(2));
                if (envelope.EnvelopeVersion != DurableExecutionEnvelopeV2.CurrentVersion ||
                    envelope.InstanceId?.Value != instance || envelope.PlanBinding?.DefinitionId is null ||
                    envelope.PlanBinding.DefinitionVersion is null || envelope.PlanBinding.PlanFingerprint is null ||
                    envelope.OwnedObligations is null || envelope.OwnedObligations.Any(o => o is null)) return null;
                return WorkerActivation.From(envelope);
            }
            if (!reader.IsDBNull(3) &&
                WorkflowEventCodec.Deserialize(nameof(WorkflowStartedEvent), reader.GetString(3)) is WorkflowStartedEvent start &&
                start.InstanceId?.Value == instance && start.DefinitionId is not null && start.DefinitionVersion is not null)
                return WorkerActivation.From(start);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException or FormatException)
        {
            // Keep this wake and the original facts for diagnostics. Advance the
            // repair cursor so a damaged record cannot stall eligible siblings.
        }
        return null;
    }

    public async Task<IReadOnlyList<WorkerBacklog>> ReadBacklogAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        await using var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        await VerifyWorkerAsync(connection, transaction, capabilities, token).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            select lane, case when @aggregate then '' else identity_key end as worker_key,
                   eligible, count(*), min(accepted_at)
            from (
                select 'start' as lane, {RequestedDefinitionSql} as identity_key,
                       {RequestedDefinitionSql} = any(@definitions) as eligible, accepted_at
                from orcacore_inbox
                where state = 'Received' and route_kind = '{InboxRouteKinds.StartOrDeliver}' and instance_id is null
                union all
                select 'publish', worker_writer_key, worker_writer_key = any(@writers) and
                       (bound_destination is null or coalesce(bound_destination = @destination, false)), enqueued_at
                from orcacore_outbox
                where state in ('Pending','Retryable') and worker_writer_key is not null
                union all
                select 'subscription', coalesce(a.worker_definition, 'missing'),
                       coalesce(({CanExecuteSql}), false), r.accepted_at
                from orcacore_inbox_fanout_targets t
                join orcacore_inbox r on r.acceptance_sequence = t.root_sequence
                left join orcacore_instance_authority a on a.instance_id = t.instance_id
                where t.state = 'Received' and t.subscription_name is not null
                union all
                select '{OutboxKinds.Continue}',
                       case when o.worker_instance_id <> o.instance_id then 'target-mismatch'
                            else coalesce(a.worker_definition, 'missing') end,
                       (o.worker_instance_id is null or o.worker_instance_id = o.instance_id)
                       and coalesce(({CanExecuteSql}), false), o.enqueued_at
                from orcacore_outbox o
                left join orcacore_instance_authority a on a.instance_id = o.instance_id
                where o.state in ('Pending','Retryable') and o.kind = '{OutboxKinds.Continue}'
            ) work
            group by lane, worker_key, eligible
            order by min(accepted_at) nulls first, worker_key, lane, eligible
            limit @limit
            """, connection, transaction);
        AddExecutorParameters(command, capabilities);
        command.Parameters.AddWithValue("definitions", capabilities.Definitions.ToArray());
        command.Parameters.AddWithValue("writers", capabilities.Writers.ToArray());
        Optional(command, "destination", NpgsqlTypes.NpgsqlDbType.Text, capabilities.Destination);
        command.Parameters.AddWithValue("aggregate", limit == 0);
        command.Parameters.AddWithValue("limit", limit == 0 ? 8 : limit);
        var groups = new List<WorkerBacklog>();
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                groups.Add(new WorkerBacklog(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2),
                    reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4)));
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return groups;
    }
}
