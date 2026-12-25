using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore : IExternalDispatchGuard
{
    private sealed record Publication(OutboxWrite Write, Guid Producer, OutboxRecordState State,
        DateTimeOffset? ClaimedUntil);

    // Keep large payload bytes in their original column. DispatchAttempt is
    // monotonic across generations and is always read from the locked row.
    private static string Metadata(OutboxWrite write) =>
        JsonSerializer.Serialize(write with { Payload = [] }, RecoveryJson.Default.OutboxWrite);

    private static OutboxWrite RestorePublication(OutboxWrite write, string? metadata)
    {
        if (metadata is null) return write;
        var stored = JsonSerializer.Deserialize(metadata, RecoveryJson.Default.OutboxWrite)
            ?? throw new InvalidDataException("Missing publication metadata.");
        if (stored.OutboxRecordId != write.OutboxRecordId || stored.Kind != write.Kind ||
            stored.WorkerWriterKey != write.WorkerWriterKey)
            throw new InvalidDataException("Publication metadata differs from its immutable record.");
        return stored with { Payload = write.Payload, DispatchAttempt = write.DispatchAttempt };
    }

    // Only the exact name that this provider writes is a state. Enum parsing also accepts numbers, other casing,
    // padding and lists of names. Such text reads as -1, which is never defined, so nothing settles or resends it.
    private static OutboxRecordState StoredOutboxState(string stored) =>
        Enum.TryParse<OutboxRecordState>(stored, out var state) && state.ToString() == stored
            ? state : (OutboxRecordState)(-1);

    private static async Task<Publication?> LockPublicationAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid id, CancellationToken token)
    {
        await using var select = new NpgsqlCommand(
            """
            select instance_id, payload, dispatch_attempt, state, claimed_until, worker_writer_key, external_metadata
            from orcacore_outbox where outbox_record_id=@id and kind=@kind for update
            """, connection, transaction);
        select.Parameters.AddWithValue("id", id);
        select.Parameters.AddWithValue("kind", OutboxKinds.WorkflowEvent);
        await using var reader = await select.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;
        var write = new OutboxWrite(new(id), OutboxKinds.WorkflowEvent, reader.GetFieldValue<byte[]>(1))
        {
            DispatchAttempt = reader.GetInt32(2),
            WorkerWriterKey = reader.IsDBNull(5) ? null : reader.GetString(5)
        };
        return new(RestorePublication(write, reader.IsDBNull(6) ? null : reader.GetString(6)), reader.GetGuid(0),
            StoredOutboxState(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4));
    }

    private static async Task SavePublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        OutboxWrite write, OutboxRecordState state, string? code, string? detail, CancellationToken token)
    {
        await using var update = new NpgsqlCommand(
            """
            update orcacore_outbox set state=@state, external_metadata=@metadata, bound_destination=@destination,
                recovery_generation=@generation, retry_not_before=@retry, poison_code=@code, poison_detail=@detail,
                claimed_until=case when @state='Claimed' then claimed_until else null end
            where outbox_record_id=@id and dispatch_attempt=@attempt
            """, connection, transaction);
        update.Parameters.AddWithValue("state", state.ToString());
        update.Parameters.AddWithValue("metadata", Metadata(write));
        update.Parameters.AddWithValue("generation", write.Generation);
        update.Parameters.AddWithValue("id", write.OutboxRecordId.Value);
        update.Parameters.AddWithValue("attempt", write.DispatchAttempt);
        Optional(update, "retry", NpgsqlDbType.TimestampTz, write.RetryNotBefore?.ToUniversalTime());
        Optional(update, "destination", NpgsqlDbType.Text, write.Destination);
        Optional(update, "code", NpgsqlDbType.Text, code);
        Optional(update, "detail", NpgsqlDbType.Text, detail);
        if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("External publication changed during settlement.");
    }

    public async Task<bool> BeginSendAsync(OutboxWrite claim, string? destination, CancellationToken token)
    {
        if (claim.Kind != OutboxKinds.WorkflowEvent) return false;
        await using var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
        if (WorkerSettlement.Current is { } grant)
            await VerifyWorkerAsync(connection, transaction, grant, token).ConfigureAwait(false);
        var publication = await LockPublicationAsync(connection, transaction, claim.OutboxRecordId.Value, token)
            .ConfigureAwait(false);
        if (publication is not { State: OutboxRecordState.Claimed } ||
            publication.Write.DispatchAttempt != claim.DispatchAttempt || claim.DispatchAttempt <= 0 ||
            publication.Write.Generation != claim.Generation || !RecoveryRules.CanSettle(publication.Write))
            return false;
        var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        var write = publication.Write;
        if (!(publication.ClaimedUntil > now))
        {
            // Persist expiration even when a later provider clock rolls back.
            await SavePublicationAsync(connection, transaction, write, OutboxRecordState.Retryable, null, null, token)
                .ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return false;
        }
        if (write.EnteredAttempt == claim.DispatchAttempt || !claim.Payload.AsSpan().SequenceEqual(write.Payload))
            return false;
        var refusal = RecoveryRules.SendRefusal(write, destination, now);
        if (refusal is null)
        {
            write = write with { MayHaveSent = true, EnteredAttempt = write.DispatchAttempt };
            await SavePublicationAsync(connection, transaction, write, OutboxRecordState.Claimed, null, null, token)
                .ConfigureAwait(false);
        }
        else
            await RefusePublicationAsync(connection, transaction, publication, refusal, now, token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return refusal is null;
    }

    private static async Task RefusePublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Publication publication, string refusal, DateTimeOffset now, CancellationToken token)
    {
        var ledger = new RecoveryLedger();
        ledger.Poison(publication.Write, publication.Producer, refusal, null, now);
        await SavePublicationAsync(connection, transaction, publication.Write, OutboxRecordState.Poisoned, refusal, null, token)
            .ConfigureAwait(false);
        await PersistLedgerAsync(connection, transaction, ledger, token).ConfigureAwait(false);
    }

    private async Task<bool> SettlePublicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Publication publication, int attempt, OutboxRecordState state, bool release,
        string? code, string? detail, CancellationToken token)
    {
        var write = publication.Write;
        if (attempt <= 0 || publication.State != OutboxRecordState.Claimed || write.DispatchAttempt != attempt ||
            !RecoveryRules.CanSettle(write))
            return false;
        var now = await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        if (!(publication.ClaimedUntil > now))
        {
            await SavePublicationAsync(connection, transaction, write, OutboxRecordState.Retryable, null, null, token)
                .ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return false;
        }
        if (!OutboxStoreRules.IsDispatchOutcome(state)) return false;
        if (write.EventIdentity is not null && !release && write.EnteredAttempt != attempt)
        {
            if (state != OutboxRecordState.Poisoned || code != RecoveryRules.MaterializationFailed ||
                WorkerSettlement.Current is null) return false;
            await RefusePublicationAsync(connection, transaction, publication, code, now, token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return true;
        }
        if (!release && state is OutboxRecordState.Retryable or OutboxRecordState.Poisoned)
        {
            write = RecoveryRules.Failure(write, now, state == OutboxRecordState.Poisoned, out var poison);
            if (poison)
            {
                state = OutboxRecordState.Poisoned;
                code ??= "publication-retry-limit";
                var ledger = new RecoveryLedger();
                ledger.Poison(write, publication.Producer, code, detail, now);
                await PersistLedgerAsync(connection, transaction, ledger, token).ConfigureAwait(false);
            }
        }
        await SavePublicationAsync(connection, transaction, write, state, code, detail, token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return true;
    }
}
