using Npgsql;
using NpgsqlTypes;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore : ISubscriptionInbox
{
    // READ COMMITTED takes the audience snapshot *after* these locks. Membership
    // writers can run concurrently. Acceptances exclude each other and writers,
    // even when the selected audience is empty or has reached capacity.
    internal static async Task LockMembershipChangeAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "lock table orcacore_subscription_members in row exclusive mode", connection, transaction);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static async Task LockEventIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        EventId id, CancellationToken token)
    {
        // A hash collision can only serialize unrelated attempts. The inbox
        // identity and fingerprint are always checked by exact equality.
        await using var command = new NpgsqlCommand(
            "select pg_advisory_xact_lock('orcacore_inbox'::regclass::int, hashtext(@id))", connection, transaction);
        command.Parameters.AddWithValue("id", id.Value);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public Task<InboxAcceptanceCommitResult> AcceptSubscriptionsAsync(InboxAcceptance acceptance,
        int maximumTargetCount, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(acceptance);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumTargetCount);
        if (acceptance.Envelope.Route.Kind != InboxRouteKinds.Subscriptions)
            throw new ArgumentException("Expected a subscriptions envelope.", nameof(acceptance));
        return AcceptAudienceAsync(acceptance, maximumTargetCount, false, token);
    }

    private sealed record Recipient(InstanceId Instance, DefinitionId Definition, string? Name,
        string? Binding, string RouteKey);

    private async Task<InboxAcceptanceCommitResult> AcceptAudienceAsync(
        InboxAcceptance acceptance, int maximum, bool fanout, CancellationToken cancellationToken)
    {
        var input = acceptance.Envelope;
        var reply = !fanout && input.Route.DefinitionId is not null ? CreateInboxRoute(input) : null;
        maximum = Math.Min(maximum, 1024);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await LockEventIdAsync(connection, transaction, input.EventId, cancellationToken).ConfigureAwait(false);
        var prior = await ReadInboxRecordAsync(connection, transaction, input.EventId, cancellationToken).ConfigureAwait(false);
        if (prior.HasValue)
        {
            return ClassifyInboxAcceptance(prior.Value, acceptance.EnvelopeFingerprint) with
            {
                DefinitionFanoutTargets = await LoadTargetIdsAsync(connection, transaction, input.EventId, cancellationToken)
                    .ConfigureAwait(false)
            };
        }

        await using (var gate = new NpgsqlCommand(
            "lock table orcacore_subscription_members in share row exclusive mode", connection, transaction))
            await gate.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        var targets = await SelectRecipientsAsync(connection, transaction, input, fanout, maximum + 1,
            cancellationToken).ConfigureAwait(false);
        if (targets.Count + (reply is null ? 0 : 1) > maximum)
            return new(InboxAcceptanceCommitDisposition.FanoutLimitExceeded, null);

        var ids = targets.Select(t => t.Instance.Value).ToArray();
        if (targets.Count > 0)
        {
            // Before Init each definition-fanout copy reserves a possible shared
            // slot. The first checkpoint assigns matching copies. From then on
            // ordinary fanout neither consumes nor requires subscriber capacity.
            await using var check = new NpgsqlCommand(
                """
                select exists (
                    select 1 from orcacore_inbox_fanout_targets t
                    left join orcacore_checkpoints c on c.instance_id = t.instance_id
                    where t.state = 'Received' and t.instance_id = any(@ids)
                      and (c.instance_id is null or
                           (t.instance_id = any(@subscribers) and t.subscription_name is not null))
                    group by t.instance_id having count(*) >= 1024)
                """, connection, transaction);
            check.Parameters.AddWithValue("ids", ids);
            check.Parameters.AddWithValue("subscribers",
                targets.Where(t => t.Name is not null).Select(t => t.Instance.Value).ToArray());
            if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
                throw new InvalidOperationException("Subscriber capacity exhausted. Retry the original event later.");
        }

        var routes = targets.Select(t => t.RouteKey).ToList();
        if (reply is not null) routes.Add(InboxRouteStorageKey(reply));
        if (routes.Count > 0)
        {
            // Lock before allocating a sequence so a concurrent matching reply
            // cannot commit and be consumed ahead of an earlier sequence.
            await using var advance = new NpgsqlCommand(
                """
                insert into orcacore_inbox_routes (route_key, revision)
                select key, 0 from unnest(@keys) as keys(key)
                order by key collate "C" on conflict do nothing;
                select route_key from orcacore_inbox_routes
                where route_key = any(@keys) order by route_key collate "C" for update;
                update orcacore_inbox_routes set revision = revision + 1 where route_key = any(@keys);
                """, connection, transaction);
            advance.Parameters.AddWithValue("keys", routes.ToArray());
            await advance.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        long rootSequence;
        await using (var command = new NpgsqlCommand(
            """
            insert into orcacore_inbox (
                instance_id, event_id, envelope_fingerprint, state, route_key, accepted_at,
                event_name, event_contract_version, correlation_id, causation_event_id, occurred_at, occurred_ticks,
                route_kind, route_instance_id, route_definition_id, route_definition_version,
                start_idempotency_key, workflow_input_content_type, workflow_input_payload,
                workflow_input_schema_digest, payload_schema_digest,
                payload_content_type, payload)
            values (
                null, @event_id, @envelope_fingerprint, @state, @route_key, @accepted_at,
                @event_name, @event_contract_version, @correlation_id, @causation_event_id, @occurred_at, @occurred_ticks,
                @route_kind, @route_instance_id, @route_definition_id, @route_definition_version,
                @start_idempotency_key, @workflow_input_content_type, @workflow_input_payload,
                @workflow_input_schema_digest, @payload_schema_digest,
                @payload_content_type, @payload)
            returning acceptance_sequence;
            """,
            connection,
            transaction))
        {
            command.Parameters.Add("route_key", NpgsqlDbType.Text).Value =
                reply is null ? DBNull.Value : InboxRouteStorageKey(reply);
            command.Parameters.AddWithValue("event_id", acceptance.Envelope.EventId.Value);
            command.Parameters.AddWithValue("envelope_fingerprint", acceptance.EnvelopeFingerprint);
            command.Parameters.AddWithValue("state", InboxRecordState.Received.ToString());
            command.Parameters.AddWithValue("accepted_at", acceptance.AcceptedAt);
            AddEnvelopeParameters(command, acceptance.Envelope);
            rootSequence = (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("PostgreSQL did not return a fanout acceptance sequence."));
        }

        if (targets.Count > 0)
        {
            await using var insert = new NpgsqlCommand(
                """
                insert into orcacore_inbox_fanout_targets
                    (event_id, root_sequence, state, instance_id, target_definition_id, subscription_name, binding_digest, route_key)
                select @id, @root, 'Received', * from unnest(@instances, @definitions, @names, @bindings, @routes)
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", input.EventId.Value);
            insert.Parameters.AddWithValue("root", rootSequence);
            insert.Parameters.AddWithValue("instances", ids);
            insert.Parameters.AddWithValue("definitions", targets.Select(t => t.Definition.Value).ToArray());
            insert.Parameters.AddWithValue("names", targets.Select(t => t.Name).ToArray());
            insert.Parameters.AddWithValue("bindings", targets.Select(t => t.Binding).ToArray());
            insert.Parameters.AddWithValue("routes", targets.Select(t => t.RouteKey).ToArray());
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(InboxAcceptanceCommitDisposition.Accepted,
            new InboxRecord(null, input.EventId, acceptance.EnvelopeFingerprint, InboxRecordState.Received)
            {
                Envelope = input, Route = reply, AcceptanceSequence = rootSequence, AcceptedAt = acceptance.AcceptedAt
            })
        {
            DefinitionFanoutTargets = targets.Select(t => t.Instance).ToArray()
        };
    }

    private static async Task<List<Recipient>> SelectRecipientsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, DurableEventEnvelope input, bool fanout, int take, CancellationToken token)
    {
        // The bounded index admits both unfiltered members and exact filters.
        // Recheck every original text value, including on hash collisions.
        const string members = """
            select * from orcacore_subscription_members
            where hashtext(event_name) = hashtext(@event) and event_version = @version
              and hashtext(wire_digest) = hashtext(@digest)
              and coalesce(hashtext(correlation_filter), 0) in (0, hashtext(@subscription_correlation))
              and event_name = @event and wire_digest = @digest
              and (correlation_filter is null or correlation_filter = @subscription_correlation)
            """;
        var sql = fanout ? $"""
            select p.instance_id, p.definition_id, m.subscription_name, m.binding_digest, m.route_key
            from orcacore_instance_projections p
            left join ({members}) m on p.instance_id = m.instance_id and p.definition_id = m.definition_id
            where p.definition_id = @definition and p.status <> all(@terminal)
            order by p.instance_id limit @take
            """ : $"""
            select instance_id, definition_id, subscription_name, binding_digest, route_key
            from ({members}) m where definition_id is distinct from @definition
            order by instance_id limit @take
            """;
        await using var select = new NpgsqlCommand(sql, connection, transaction);
        select.Parameters.Add("definition", NpgsqlDbType.Uuid).Value = (object?)input.Route.DefinitionId?.Value ?? DBNull.Value;
        select.Parameters.AddWithValue("event", input.EventName);
        select.Parameters.AddWithValue("version", input.EventContractVersion);
        select.Parameters.Add("digest", NpgsqlDbType.Text).Value = (object?)input.PayloadSchemaDigest ?? DBNull.Value;
        select.Parameters.AddWithValue("subscription_correlation", input.CorrelationId.Value);
        select.Parameters.AddWithValue("take", take);
        if (fanout) select.Parameters.AddWithValue("terminal", TerminalStatuses.Select(s => s.ToString()).ToArray());
        var result = new List<Recipient>();
        await using var reader = await select.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var instance = InstanceId.Parse(reader.GetGuid(0).ToString());
            var definition = DefinitionId.Parse(reader.GetGuid(1).ToString());
            result.Add(new(instance, definition, reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? InboxRouteStorageKey(InboxRouteKey.DefinitionFanoutTarget(instance, definition,
                    EventName.Create(input.EventName), new EventContractVersion(input.EventContractVersion),
                    input.CorrelationId)) : reader.GetString(4)));
        }
        return result;
    }

    // Include both old and new route revisions in the append's usual sorted
    // locking pass. Membership cannot acquire new pending copies behind this
    // read. Poison and consumption can only remove candidates.
    private static async Task<string[]> PendingMembershipRoutesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, ProviderCommitBatch batch, CancellationToken token)
    {
        var instance = batch.StreamId.InstanceId;
        await using var command = new NpgsqlCommand(
            """
            select route_key from orcacore_inbox_fanout_targets
            where instance_id = @instance and state = 'Received'
              and (@membership or (generation > 0 and binding_digest is null))
            union
            select route_key from orcacore_inbox
            where instance_id = @instance and state = 'Received' and route_key is not null
              and (@terminal or generation > 0)
            """, connection, transaction);
        command.Parameters.AddWithValue("instance", instance.Value);
        command.Parameters.AddWithValue("terminal", batch.InboxTargetPoisonOperations.Count > 0);
        command.Parameters.AddWithValue("membership", batch.InboxTargetPoisonOperations.Count > 0 ||
            batch.Subscriptions is { Length: > 0 });
        var keys = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            keys.Add(reader.GetString(0));
        if (keys.Count != 0 && batch.Subscriptions is { Length: > 0 } interests)
            keys.AddRange(interests.Select(s => InboxRouteStorageKey(
                InboxRouteKey.SubscriptionTarget(instance, batch.Checkpoint!.DefinitionId!, s.Name))));
        return keys.ToArray();
    }

    private static async Task ApplyMembershipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ProviderCommitBatch batch, CancellationToken token)
    {
        var id = batch.StreamId.InstanceId;
        if (batch.InboxTargetPoisonOperations.Count > 0)
        {
            await using var retire = new NpgsqlCommand(
                """
                delete from orcacore_subscription_members where instance_id = @id;
                """, connection, transaction);
            retire.Parameters.AddWithValue("id", id.Value);
            await retire.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            return;
        }

        var definition = batch.Checkpoint?.DefinitionId
            ?? throw new InvalidOperationException("Subscription activation requires a definition checkpoint.");
        var members = (from interest in batch.Subscriptions!
                       from member in interest.Members
                       select (Interest: interest, Member: member)).ToArray();
        await using var register = new NpgsqlCommand(
            """
            insert into orcacore_subscription_members (
                instance_id, definition_id, subscription_name, correlation_filter, binding_digest, route_key,
                event_name, event_version, wire_digest, nominal)
            select @id, @definition, * from unnest(@names, @filters, @bindings, @routes, @events, @versions, @digests, @nominals)
            where not exists (select 1 from orcacore_subscription_members where instance_id = @id);

            update orcacore_inbox_fanout_targets t
            set subscription_name = m.subscription_name, binding_digest = m.binding_digest,
                route_key = m.route_key, revision = t.revision + 1
            from orcacore_inbox r
            join orcacore_subscription_members m
              on m.event_name = r.event_name and m.event_version = r.event_contract_version
             and m.wire_digest = r.payload_schema_digest
             and (m.correlation_filter is null or m.correlation_filter = r.correlation_id)
            where t.instance_id = @id and t.state = 'Received' and t.subscription_name is null
              and t.root_sequence = r.acceptance_sequence and t.instance_id = m.instance_id
              and t.target_definition_id = m.definition_id
            """, connection, transaction);
        register.Parameters.AddWithValue("id", id.Value);
        register.Parameters.AddWithValue("definition", definition.Value);
        register.Parameters.AddWithValue("names", members.Select(m => m.Interest.Name).ToArray());
        register.Parameters.AddWithValue("filters", members.Select(m => m.Interest.Correlation).ToArray());
        register.Parameters.AddWithValue("bindings", members.Select(m => m.Interest.BindingDigest).ToArray());
        register.Parameters.AddWithValue("routes", members.Select(m => InboxRouteStorageKey(
            InboxRouteKey.SubscriptionTarget(id, definition, m.Interest.Name))).ToArray());
        register.Parameters.AddWithValue("events", members.Select(m => m.Member.EventName).ToArray());
        register.Parameters.AddWithValue("versions", members.Select(m => m.Member.Version).ToArray());
        register.Parameters.AddWithValue("digests", members.Select(m => m.Member.WireDigest).ToArray());
        register.Parameters.AddWithValue("nominals", members.Select(m => m.Member.Nominal).ToArray());
        await register.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
