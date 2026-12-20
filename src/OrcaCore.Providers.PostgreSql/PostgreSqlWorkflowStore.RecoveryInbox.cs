using Npgsql;
using NpgsqlTypes;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore
{
    private sealed record InboxRepair(InboxRecord Row, InstanceAuthority? Authority,
        WorkflowProjectionSnapshot? Snapshot, DurableSubscription? Interest, int Pending, long RouteRevision, DateTimeOffset? WaitDeadline);

    private async Task RefreshUnboundEpisodesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ProviderCommitBatch batch, CancellationToken token)
    {
        var routes = batch.InboxRouteMutations.Where(m => m.Route.Kind == InboxRouteKinds.Correlation)
            .Select(m => InboxRouteStorageKey(m.Route)).ToArray();
        await RefreshUnboundEpisodesAsync(connection, transaction, routes,
            batch.StartIdempotencyOperations.Select(s => s.IdempotencyKey).ToArray(), token).ConfigureAwait(false);
    }

    private async Task RefreshUnboundEpisodesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string[] routes, string[] starts, CancellationToken token)
    {
        if (routes.Length == 0 && starts.Length == 0) return;
        await using var command = new NpgsqlCommand(
            """
            select e.body from orcacore_failure_episodes e
            join orcacore_inbox i on i.event_id=e.event_id
            where e.direction=0 and e.status=0 and e.target_id is null and i.instance_id is null
              and (i.route_key=any(@routes) or i.start_idempotency_key=any(@starts))
            order by e.episode_id for update of e
            """, connection, transaction);
        command.Parameters.AddWithValue("routes", routes);
        command.Parameters.AddWithValue("starts", starts);
        var ledger = new RecoveryLedger();
        await LoadEpisodesAsync(command, ledger, token).ConfigureAwait(false);
        if (ledger.Episodes.Count == 0) return;
        var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        foreach (var id in ledger.Episodes.Keys.ToArray()) ledger.BindingChanged(id, now);
        await PersistLedgerAsync(connection, transaction, ledger, token).ConfigureAwait(false);
    }

    private static bool IsCopy(InboxRecord row) =>
        row.Route?.Kind is InboxRouteKinds.SubscriptionTarget or InboxRouteKinds.DefinitionFanoutTarget;

    private static async Task<InboxRecord?> DeliveryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        InboxRecordIdentity identity, CancellationToken token)
    {
        var root = await ReadInboxRecordAsync(connection, transaction, identity.EventId, token).ConfigureAwait(false);
        if (!root.HasValue) return null;
        var row = root.Value;
        if (identity.TargetInstanceId is { } target && !target.Equals(row.InstanceId))
        {
            if (row.Envelope?.Route.Kind is not (InboxRouteKinds.Subscriptions or InboxRouteKinds.DefinitionFanout))
                return null;
            return (await LoadTargetsAsync(connection, row, target, token, transaction).ConfigureAwait(false)).SingleOrDefault();
        }
        return row.Envelope?.Route is { Kind: InboxRouteKinds.DefinitionFanout } or
            { Kind: InboxRouteKinds.Subscriptions, DefinitionId: null } ? null : row;
    }

    private static async Task<InboxRecordIdentity?> FindDeliveryAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long order, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            """
            select event_id, null::uuid from orcacore_inbox where acceptance_sequence = @order
            union all
            select event_id, instance_id from orcacore_inbox_fanout_targets where acceptance_sequence = @order
            """, connection, transaction);
        command.Parameters.AddWithValue("order", order);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.ReadAsync(token).ConfigureAwait(false)
            ? new(EventId.Create(reader.GetString(0)), reader.IsDBNull(1) ? null : InstanceId.Parse(reader.GetGuid(1).ToString()))
            : null;
    }

    private async Task<InboxRepair?> LockRepairAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FailureEpisode prior, CancellationToken token)
    {
        var identity = await FindDeliveryAsync(connection, transaction, prior.Order, token).ConfigureAwait(false);
        if (identity is null) return null;
        await LockEventIdAsync(connection, transaction, identity.EventId, token).ConfigureAwait(false);
        // Revalidate the original membership and count while new admissions,
        // other redrives, Init, maintenance and retirement are excluded.
        await using (var gate = new NpgsqlCommand(
            "lock table orcacore_subscription_members in share row exclusive mode", connection, transaction))
            await gate.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        var row = await DeliveryAsync(connection, transaction, identity, token).ConfigureAwait(false);
        if (row is null || row.AcceptanceSequence != prior.Order) return null;
        if (row.Envelope?.Route.StartIdempotencyKey is { } start)
            await LockStartIdempotencyKeyAsync(connection, transaction, start, token).ConfigureAwait(false);
        var revision = row.Route is null ? 0 :
            await LockInboxRouteAsync(connection, transaction, row.Route, token).ConfigureAwait(false);
        InstanceAuthority? owner = null;
        WorkflowProjectionSnapshot? snapshot = null;
        DurableSubscription? interest = null;
        var pending = 0;
        DateTimeOffset? deadline = null;
        if (row.InstanceId is { } instance)
        {
            (owner, _) = await Authority.LockAsync(connection, transaction, instance.Value, token).ConfigureAwait(false);
            snapshot = await PostgreSqlProjectionStore.ReadForRecoveryAsync(connection, transaction, instance, token)
                .ConfigureAwait(false);
            if (row.MatchedWaitId is { } pinned)
            {
                // Only a proven active wait without an alarm has no deadline.
                deadline = DateTimeOffset.MinValue;
                await using var runtime = new NpgsqlCommand(
                    "select runtime_state from orcacore_checkpoints where instance_id=@id", connection, transaction);
                runtime.Parameters.AddWithValue("id", instance.Value);
                await using var state = await runtime.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (await state.ReadAsync(token).ConfigureAwait(false))
                {
                    var checkpoint = ReadRuntimeState(state, 0);
                    var wait = checkpoint.ActiveWaits.FirstOrDefault(w => w.WaitId.Equals(pinned));
                    if (wait is not null)
                        deadline = wait.TimeoutTimerId is { } timeout
                            ? checkpoint.ActiveTimers.FirstOrDefault(t => t.TimerId.Equals(timeout))?.FireAt
                                ?? DateTimeOffset.MinValue
                            : null;
                }
            }
            if (row.Route?.Kind == InboxRouteKinds.SubscriptionTarget)
            {
                await using var command = new NpgsqlCommand(
                    """
                    select subscription_name, correlation_filter, binding_digest, event_name, event_version, wire_digest, nominal
                    from orcacore_subscription_members where instance_id=@instance and definition_id=@definition
                      and subscription_name=@name and binding_digest=@binding;
                    select count(*) from orcacore_inbox_fanout_targets t
                    left join orcacore_checkpoints c on c.instance_id=t.instance_id
                    where t.instance_id=@instance and t.state='Received'
                      and (t.subscription_name is not null or c.instance_id is null)
                    """, connection, transaction);
                command.Parameters.AddWithValue("instance", instance.Value);
                command.Parameters.AddWithValue("definition", row.Route.DefinitionId!.Value);
                command.Parameters.AddWithValue("name", row.Route.EventName.Value);
                Optional(command, "binding", NpgsqlDbType.Text, row.BindingDigest);
                var members = new List<DurableSubscriptionMember>();
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    interest ??= new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.GetString(2), []);
                    members.Add(new(reader.GetString(3), reader.GetInt32(4), reader.GetString(5), reader.GetString(6)));
                }
                if (interest is not null) interest = interest with { Members = members.ToArray() };
                await reader.NextResultAsync(token).ConfigureAwait(false);
                await reader.ReadAsync(token).ConfigureAwait(false);
                pending = checked((int)reader.GetInt64(0));
            }
        }
        // Re-read after acquiring the route and authority. Never reconstruct a
        // destination from a fresh correlation lookup on an unbound failure.
        var current = await DeliveryAsync(connection, transaction, identity, token).ConfigureAwait(false);
        return current?.Revision == row.Revision ? new(row, owner, snapshot, interest, pending, revision, deadline) : null;
    }

    private static async Task UpdateDeliveryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        InboxRecord previous, InboxRecord next, CancellationToken token)
    {
        var table = IsCopy(previous) ? "orcacore_inbox_fanout_targets" : "orcacore_inbox";
        await using var command = new NpgsqlCommand(
            $"""
            update {table} set state=@state, revision=@revision, generation=@generation,
                instance_id=coalesce(instance_id,@instance), matched_wait_id=coalesce(matched_wait_id,@wait),
                matched_wait_sequence=coalesce(matched_wait_sequence,@sequence),
                handoff_failure_count=@count, handoff_retry_not_before=@retry,
                first_failure_at=@first, last_failure_at=@last, poison_code=@code, poison_detail=@detail
            where acceptance_sequence=@order and generation=@old_generation
              and revision=@old_revision and state=@old_state
            """, connection, transaction);
        command.Parameters.AddWithValue("state", next.State.ToString());
        command.Parameters.AddWithValue("revision", next.Revision);
        command.Parameters.AddWithValue("generation", next.Generation);
        Optional(command, "instance", NpgsqlDbType.Uuid, next.InstanceId?.Value);
        Optional(command, "wait", NpgsqlDbType.Uuid, next.MatchedWaitId?.Value);
        Optional(command, "sequence", NpgsqlDbType.Bigint, next.MatchedWaitSequence);
        command.Parameters.AddWithValue("count", next.HandoffFailureCount);
        Optional(command, "retry", NpgsqlDbType.TimestampTz, next.HandoffRetryNotBefore?.ToUniversalTime());
        Optional(command, "first", NpgsqlDbType.TimestampTz, next.FirstFailureAt?.ToUniversalTime());
        Optional(command, "last", NpgsqlDbType.TimestampTz, next.LastFailureAt?.ToUniversalTime());
        Optional(command, "code", NpgsqlDbType.Text, next.PoisonCode);
        Optional(command, "detail", NpgsqlDbType.Text, next.PoisonDetail);
        command.Parameters.AddWithValue("order", previous.AcceptanceSequence);
        command.Parameters.AddWithValue("old_generation", previous.Generation);
        command.Parameters.AddWithValue("old_revision", previous.Revision);
        command.Parameters.AddWithValue("old_state", previous.State.ToString());
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Delivery changed while committing recovery.");
    }

    public Task MarkPoisonedAsync(EventId eventId, InboxRecordState expectedState, string code,
        string? detail, CancellationToken cancellationToken) =>
        MarkPoisonedAsync(new InboxRecordIdentity(eventId), expectedState, code, detail, cancellationToken);

    public Task MarkPoisonedAsync(InboxRecordIdentity recordIdentity, InboxRecordState expectedState,
        string code, string? detail, CancellationToken cancellationToken) =>
        FailDeliveryAsync(recordIdentity, expectedState, null, 0, null, code, detail, cancellationToken);

    public Task RecordHandoffFailureAsync(EventId eventId, InboxRecordState expectedState, int expectedFailureCount,
        int maxFailureCount, DateTimeOffset retryNotBefore, string code, string? detail,
        CancellationToken cancellationToken) =>
        RecordHandoffFailureAsync(new InboxRecordIdentity(eventId), expectedState, expectedFailureCount,
            maxFailureCount, retryNotBefore, code, detail, cancellationToken);

    public Task RecordHandoffFailureAsync(InboxRecordIdentity recordIdentity, InboxRecordState expectedState,
        int expectedFailureCount, int maxFailureCount, DateTimeOffset retryNotBefore, string code,
        string? detail, CancellationToken cancellationToken) =>
        FailDeliveryAsync(recordIdentity, expectedState, expectedFailureCount, maxFailureCount, retryNotBefore,
            code, detail, cancellationToken);

    private async Task FailDeliveryAsync(InboxRecordIdentity identity, InboxRecordState expectedState,
        int? failures, int limit, DateTimeOffset? retry, string code, string? detail, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(identity.EventId);
        if (failures.HasValue) ValidateHandoffFailureArguments(failures.Value, limit, code);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (expectedState != InboxRecordState.Received) return;

        await using var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        await LockEventIdAsync(connection, transaction, identity.EventId, token).ConfigureAwait(false);
        await LockMembershipChangeAsync(connection, transaction, token).ConfigureAwait(false);
        var row = await DeliveryAsync(connection, transaction, identity, token).ConfigureAwait(false);
        if (row?.State != expectedState || !RecoveryRules.CanFail(row)) return;
        var startKey = row.Envelope?.Route.StartIdempotencyKey;
        if (startKey is not null)
            await LockStartIdempotencyKeyAsync(connection, transaction, startKey, token).ConfigureAwait(false);
        var revision = row.Route is null ? 0 :
            await LockInboxRouteAsync(connection, transaction, row.Route, token).ConfigureAwait(false);
        InstanceAuthority? owner = null;
        WorkflowProjectionSnapshot? snapshot = null;
        var target = row.InstanceId?.Value ?? InboxFailureScope.Current?.Target;
        if (target is { } instance)
        {
            (owner, _) = await Authority.LockAsync(connection, transaction, instance, token).ConfigureAwait(false);
            snapshot = await PostgreSqlProjectionStore.ReadForRecoveryAsync(connection, transaction,
                InstanceId.Parse(instance.ToString()), token).ConfigureAwait(false);
        }
        var latest = await DeliveryAsync(connection, transaction, identity, token).ConfigureAwait(false);
        if (latest?.State != expectedState || !Equals(latest.Route, row.Route) || !RecoveryRules.CanFail(latest) ||
            (failures.HasValue && latest.HandoffFailureCount != failures.Value)) return;
        var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        var captured = RecoveryRules.CaptureWait(latest, owner, snapshot, now);
        if (owner is not null)
            await Authority.SaveAsync(connection, transaction, owner, token).ConfigureAwait(false);

        var poison = failures is null || failures + 1 >= limit;
        var ledger = new RecoveryLedger();
        async Task RecordAsync(InboxRecord previous, InboxRecord evidence)
        {
            var next = evidence with
            {
                State = poison ? InboxRecordState.Poisoned : InboxRecordState.Received,
                PoisonCode = poison ? code : null, PoisonDetail = poison ? detail : null,
                FirstFailureAt = evidence.FirstFailureAt ?? now, LastFailureAt = now,
                HandoffFailureCount = evidence.HandoffFailureCount + 1,
                HandoffRetryNotBefore = poison ? null : retry, Revision = previous.Revision + 1
            };
            await UpdateDeliveryAsync(connection, transaction, previous, next, token).ConfigureAwait(false);
            if (poison) ledger.Poison(next, now);
        }

        await RecordAsync(latest, captured).ConfigureAwait(false);
        if (poison && failures is null && startKey is not null && latest.InstanceId is null)
        {
            // A rejected pending start owns all still-unbound events on the
            // intent. Each retained obligation gets independent evidence.
            await using var command = new NpgsqlCommand(
                """
                update orcacore_pending_start_intents set state='Poisoned',poison_code=@code,poison_detail=@detail
                where start_idempotency_key=@key and state='Pending';
                select event_id from orcacore_inbox where start_idempotency_key=@key
                  and instance_id is null and state='Received' and generation=0 order by acceptance_sequence
                """, connection, transaction);
            command.Parameters.AddWithValue("key", startKey);
            command.Parameters.AddWithValue("code", code);
            Optional(command, "detail", NpgsqlDbType.Text, detail);
            var pending = new List<EventId>();
            await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                while (await reader.ReadAsync(token).ConfigureAwait(false)) pending.Add(EventId.Create(reader.GetString(0)));
            await RefreshUnboundEpisodesAsync(connection, transaction, [], [startKey], token).ConfigureAwait(false);
            foreach (var id in pending)
                if (await DeliveryAsync(connection, transaction, new(id), token).ConfigureAwait(false) is { } sibling)
                    await RecordAsync(sibling, sibling).ConfigureAwait(false);
        }
        if ((poison || captured.MatchedWaitId != latest.MatchedWaitId) && latest.Route is { } route)
            await SetInboxRouteRevisionAsync(connection, transaction, route, revision + 1, token).ConfigureAwait(false);
        await PersistLedgerAsync(connection, transaction, ledger, token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
    }

    private async Task CloseDeliveriesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ProviderCommitBatch batch, CancellationToken token)
    {
        var instance = batch.StreamId.InstanceId;
        var failure = batch.InboxTargetPoisonOperations.FirstOrDefault();
        var terminal = failure is not null;
        var ledger = new RecoveryLedger();
        var poisoned = batch.InboxOperations.Where(operation => operation.State == InboxRecordState.Poisoned).ToArray();
        if (!terminal && batch.ProjectionOperations.Count == 0 && poisoned.Length == 0) return;
        var candidates = new List<InboxRecordIdentity>();
        if (terminal || batch.ProjectionOperations.Count != 0)
        {
            await using var select = new NpgsqlCommand(
                """
                select event_id, null::uuid from orcacore_inbox
                where instance_id=@id and state='Received' and (@terminal or generation>0)
                union all
                select event_id, instance_id from orcacore_inbox_fanout_targets
                where instance_id=@id and state='Received' and (@terminal or generation>0)
                """, connection, transaction);
            select.Parameters.AddWithValue("id", instance.Value);
            select.Parameters.AddWithValue("terminal", terminal);
            await using var reader = await select.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                candidates.Add(new(EventId.Create(reader.GetString(0)), reader.IsDBNull(1) ? null : instance));
        }
        if (terminal || batch.ProjectionOperations.Count != 0)
        {
            await using var open = new NpgsqlCommand(
                """
                select body from orcacore_failure_episodes
                where target_id=@id and status=0
                order by episode_id for update
                """, connection, transaction);
            open.Parameters.AddWithValue("id", instance.Value);
            await LoadEpisodesAsync(open, ledger, token).ConfigureAwait(false);
            if (!terminal)
                foreach (var episode in ledger.Episodes.Values.Where(e => e.WaitId is null || e.ClosureOnly).ToArray())
                    ledger.Episodes.Remove(episode.Id);
        }
        if (ledger.Episodes.Count == 0 && candidates.Count == 0 && poisoned.Length == 0) return;
        var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        var snapshot = terminal ? null :
            await PostgreSqlProjectionStore.ReadForRecoveryAsync(connection, transaction, instance, token).ConfigureAwait(false);
        if (terminal)
            ledger.Retire(instance.Value, now);
        else if (snapshot is not null)
        {
            foreach (var episode in ledger.Episodes.Values.ToArray())
                if (episode.Binding is null && episode.WaitId is not null &&
                    !snapshot.ActiveWaits.Any(wait => wait.WaitId.ToString() == episode.WaitId &&
                        wait.WaitSequence == episode.WaitSequence && wait.Subscription is null))
                    ledger.RetireWait(episode.Id, now);
        }
        foreach (var identity in candidates)
        {
            var row = await DeliveryAsync(connection, transaction, identity, token).ConfigureAwait(false);
            if (row is not { State: InboxRecordState.Received } ||
                !terminal && (snapshot is null || !RecoveryRules.LostWait(row, snapshot))) continue;
            var next = row with
            {
                Revision = row.Revision + 1, State = InboxRecordState.Poisoned,
                PoisonCode = terminal && IsCopy(row) ? DurableInboxPoisonCodes.FanoutTargetTerminal : failure?.Code ?? "original-wait-ended",
                PoisonDetail = IsCopy(row) ? null : failure?.Detail,
                FirstFailureAt = row.FirstFailureAt ?? now, LastFailureAt = now, HandoffRetryNotBefore = null
            };
            await UpdateDeliveryAsync(connection, transaction, row, next, token).ConfigureAwait(false);
            ledger.Poison(next, now, true);
        }
        foreach (var operation in poisoned)
        {
            var row = await DeliveryAsync(connection, transaction, new(operation.EventId, operation.TargetInstanceId), token)
                .ConfigureAwait(false);
            if (row is { State: InboxRecordState.Poisoned })
                ledger.Poison(row, now, terminal);
        }
        await PersistLedgerAsync(connection, transaction, ledger, token).ConfigureAwait(false);
    }
}
