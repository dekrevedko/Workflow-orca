using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(FailureEpisode))]
[JsonSerializable(typeof(RecoveryAudit))]
[JsonSerializable(typeof(RecoveryReceipt))]
[JsonSerializable(typeof(OutboxWrite))]
internal sealed partial class RecoveryJson : JsonSerializerContext;

internal sealed partial class PostgreSqlWorkflowStore : IDeadLetterBackend
{
    private static void Optional(NpgsqlCommand command, string name, NpgsqlDbType type, object? value) =>
        command.Parameters.Add(name, type).Value = value ?? DBNull.Value;

    private static async Task PersistLedgerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RecoveryLedger ledger, CancellationToken token)
    {
        // Episodes are immutable except for retirement/resolution. The command
        // path locks the current revision before converting it to its successor.
        foreach (var e in ledger.Episodes.Values)
        {
            await using var command = new NpgsqlCommand(
                """
                insert into orcacore_failure_episodes
                    (episode_id, delivery_id, generation, revision, direction, status, target_id, producer_id,
                     publication_id, event_id, event_version, failed_at, reason, body)
                values (@id,@delivery,@generation,@revision,@direction,@status,@target,@producer,
                        @publication,@event,@version,@at,@reason,@body)
                on conflict (episode_id) do update
                    set revision = excluded.revision, status = excluded.status, body = excluded.body
                    where orcacore_failure_episodes.revision < excluded.revision
                """, connection, transaction);
            command.Parameters.AddWithValue("id", e.Id);
            command.Parameters.AddWithValue("delivery", e.DeliveryId);
            command.Parameters.AddWithValue("generation", e.Generation);
            command.Parameters.AddWithValue("revision", e.Revision);
            command.Parameters.AddWithValue("direction", (int)e.Direction);
            command.Parameters.AddWithValue("status", (int)e.Status);
            Optional(command, "target", NpgsqlDbType.Uuid, e.Target);
            Optional(command, "producer", NpgsqlDbType.Uuid, e.Producer);
            Optional(command, "publication", NpgsqlDbType.Uuid, e.Publication);
            command.Parameters.AddWithValue("event", e.EventId);
            command.Parameters.AddWithValue("version", e.Version);
            command.Parameters.AddWithValue("at", e.FailedAt);
            command.Parameters.AddWithValue("reason", e.Reason);
            command.Parameters.AddWithValue("body", JsonSerializer.Serialize(e, RecoveryJson.Default.FailureEpisode));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        foreach (var item in ledger.Receipts.Values)
        {
            await using var command = new NpgsqlCommand(
                "insert into orcacore_recovery_receipts values (@id,@body) on conflict do nothing", connection, transaction);
            command.Parameters.AddWithValue("id", item.RequestId);
            command.Parameters.AddWithValue("body", JsonSerializer.Serialize(item, RecoveryJson.Default.RecoveryReceipt));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        foreach (var item in ledger.Audit)
        {
            await using var command = new NpgsqlCommand(
                "insert into orcacore_recovery_audit(episode_id,body) values (@id,@body)", connection, transaction);
            Optional(command, "id", NpgsqlDbType.Uuid, item.EpisodeId);
            command.Parameters.AddWithValue("body", JsonSerializer.Serialize(item, RecoveryJson.Default.RecoveryAudit));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static async Task LoadEpisodesAsync(NpgsqlCommand command, RecoveryLedger ledger, CancellationToken token)
    {
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var episode = JsonSerializer.Deserialize(reader.GetString(0), RecoveryJson.Default.FailureEpisode)
                ?? throw new InvalidDataException("Missing failure evidence.");
            ledger.Episodes[episode.Id] = episode;
        }
    }

    private static async Task LoadPageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RecoveryPage page, RecoveryLedger ledger, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            """
            select body from orcacore_failure_episodes
            where (@direction is null or direction = @direction)
              and (@status is null or status = @status)
              and (@reason is null or reason = @reason)
              and (@version is null or event_version = @version)
              and (@target is null or target_id = @target)
              and (@event is null or event_id = @event)
              and (@after is null or (failed_at,episode_id) > (@after,@cursor))
            order by failed_at, episode_id limit @take
            """, connection, transaction);
        Optional(command, "direction", NpgsqlDbType.Integer, (int?)page.Direction);
        Optional(command, "status", NpgsqlDbType.Integer, (int?)page.Status);
        Optional(command, "reason", NpgsqlDbType.Text, page.Reason);
        Optional(command, "version", NpgsqlDbType.Integer, page.Version);
        Optional(command, "target", NpgsqlDbType.Uuid, page.Target);
        Optional(command, "event", NpgsqlDbType.Text, page.EventId);
        Optional(command, "after", NpgsqlDbType.TimestampTz, page.AfterTime?.ToUniversalTime());
        Optional(command, "cursor", NpgsqlDbType.Uuid, page.AfterId);
        command.Parameters.AddWithValue("take", checked(page.Limit + 1));
        await LoadEpisodesAsync(command, ledger, token).ConfigureAwait(false);
    }

    private static async Task<FailureEpisode?> EpisodeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid id, bool update, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "select body from orcacore_failure_episodes where episode_id = @id" + (update ? " for update" : ""),
            connection, transaction);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is string body
            ? JsonSerializer.Deserialize(body, RecoveryJson.Default.FailureEpisode) : null;
    }

    public async Task<RecoveryResponse> ExecuteRecoveryAsync(RecoveryRequest request, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token)
            .ConfigureAwait(false);
        var ledger = new RecoveryLedger { PartialSelection = true };
        Guid store;
        await using (var scope = new NpgsqlCommand(
            "select incarnation from orcacore_execution_store where protocol = 1 for share", connection, transaction))
            store = (Guid)(await scope.ExecuteScalarAsync(token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Missing workflow store incarnation."));
        var authorized = request.Authorized && request.Scope == store;
        if (authorized && request.IsCommand)
        {
            // Serialize even first use of a request ID. Equality is checked by
            // the immutable receipt, not by this advisory lock hash.
            await using var gate = new NpgsqlCommand(
                "select pg_advisory_xact_lock('orcacore_recovery_receipts'::regclass::int,hashtext(@id::text))",
                connection, transaction);
            gate.Parameters.AddWithValue("id", request.RequestId);
            await gate.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            await using var receipt = new NpgsqlCommand(
                "select body from orcacore_recovery_receipts where request_id=@id", connection, transaction);
            receipt.Parameters.AddWithValue("id", request.RequestId);
            if (await receipt.ExecuteScalarAsync(token).ConfigureAwait(false) is string body)
                ledger.Receipts.Add(request.RequestId, JsonSerializer.Deserialize(body, RecoveryJson.Default.RecoveryReceipt)!);
        }

        InboxRepair? inbox = null;
        Publication? publication = null;
        if (authorized && request.Page is { } page)
            await LoadPageAsync(connection, transaction, page, ledger, token).ConfigureAwait(false);
        if (authorized && request.EpisodeId is { } id && ledger.Receipts.Count == 0)
        {
            var prior = await EpisodeAsync(connection, transaction, id, false, token).ConfigureAwait(false);
            if (request.IsCommand && prior is { Status: DeadLetterStatus.Open })
            {
                // Acquire route, authority, and delivery locks before the
                // episode. This is also the order used by terminal cleanup.
                if (prior.Publication is { } record)
                    publication = await LockPublicationAsync(connection, transaction, record, token).ConfigureAwait(false);
                else
                    inbox = await LockRepairAsync(connection, transaction, prior, token).ConfigureAwait(false);
                prior = await EpisodeAsync(connection, transaction, id, true, token).ConfigureAwait(false);
            }
            if (prior is not null) ledger.Episodes[id] = prior;
        }

        var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        InboxRecord? scheduled = null;
        OutboxWrite? resend = null;
        var response = ledger.Execute(request, store, now, e =>
            e.Publication.HasValue
                ? RecoveryRules.Outbox(request, e, publication?.Write, publication?.State ?? OutboxRecordState.Poisoned,
                    now, out resend)
                : RecoveryRules.Inbox(request, e, inbox?.Row, inbox?.Authority, inbox?.Snapshot,
                    inbox?.Interest, inbox?.Pending ?? 0, now, out scheduled, inbox?.WaitDeadline));
        if (inbox?.Authority is { } owner)
            await Authority.SaveAsync(connection, transaction, owner, token).ConfigureAwait(false);
        if (scheduled is not null)
        {
            await UpdateDeliveryAsync(connection, transaction, inbox!.Row, scheduled, token).ConfigureAwait(false);
            await SetInboxRouteRevisionAsync(connection, transaction, scheduled.Route!, inbox.RouteRevision + 1, token)
                .ConfigureAwait(false);
        }
        if (resend is not null)
            await SavePublicationAsync(connection, transaction, resend, OutboxRecordState.Pending, null, null, token)
                .ConfigureAwait(false);
        if (!request.IsCommand) ledger.Episodes.Clear();
        await PersistLedgerAsync(connection, transaction, ledger, token).ConfigureAwait(false);
        var metrics = new List<(DeadLetterDirection Direction, DeadLetterStatus Status, long Count, DateTimeOffset? Oldest, string Reason)>();
        if (authorized && request.Page is { AfterId: null })
        {
            await using var counters = new NpgsqlCommand(
                $"""
                with summary as (
                    select direction, status, count(*) as total, min(failed_at) as oldest,
                        case when reason='changed-destination' then 'destination'
                             when reason='resend-not-safe' then 'unsafe'
                             when reason in ('{DurableInboxPoisonCodes.TargetTerminal}','{DurableInboxPoisonCodes.FanoutTargetTerminal}','wait-replaced') then 'terminal'
                             else 'failure' end as category
                    from orcacore_failure_episodes group by direction, status, category)
                select d,s,coalesce(total,0),oldest,k
                from generate_series(0,1) d cross join generate_series(0,2) s
                cross join unnest(array['destination','unsafe','terminal','failure']) k
                left join summary on direction=d and status=s and category=k
                """, connection, transaction);
            await using var reader = await counters.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                metrics.Add(((DeadLetterDirection)reader.GetInt32(0), (DeadLetterStatus)reader.GetInt32(1),
                    reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3), reader.GetString(4)));
        }
        await transaction.CommitAsync(token).ConfigureAwait(false);
        foreach (var item in metrics)
            RecoveryLedger.Observe(item.Direction, item.Status, item.Count, item.Oldest, now, item.Reason);
        return response;
    }
}
