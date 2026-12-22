using System.Data;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStore
{
    private string Prefix => SqlServerSchema.QuoteSchema(documents.Schema) + ".";

    private async Task<TResult> TransactionAsync<TResult>(
        Func<SqlConnection, SqlTransaction, SqlServerWorkflowRecords, CancellationToken, Task<TResult>> work,
        CancellationToken token, bool exclusive = false)
    {
        await documents.InitializeAsync(token).ConfigureAwait(false);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var started = false;
        while (true)
        {
            var connection = new SqlConnection(documents.ConnectionString);
            try
            {
                return await SqlServerWriteLifetime.ExecuteAsync(connection, async () =>
                {
                    await connection.OpenAsync(budget.Token).ConfigureAwait(false);
                    return (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, budget.Token)
                        .ConfigureAwait(false);
                }, async transaction =>
                {
                    if (!started) budget.CancelAfter(TimeSpan.FromSeconds(10));
                    started = true;
                    var records = new SqlServerWorkflowRecords(connection, transaction, Prefix);
                    await using (var bounds = records.Command("set lock_timeout 5000"))
                        await bounds.ExecuteNonQueryAsync(budget.Token).ConfigureAwait(false);
                    await documents.PinAsync(connection, transaction, exclusive, budget.Token).ConfigureAwait(false);
                    var result = await work(connection, transaction, records, budget.Token).ConfigureAwait(false);
                    await transaction.CommitAsync(budget.Token).ConfigureAwait(false);
                    return result;
                }).ConfigureAwait(false);
            }
            catch (SqlServerWorkflowRecords.RoutingChangedException)
            {
                // Only raised before mutation. Disposal has rolled back the old reservations.
                budget.Token.ThrowIfCancellationRequested();
            }
        }
    }

    private Task<TResult> ChangeAsync<TResult>(
        Func<SqlServerWorkflowStateEngine, Task<TResult>> operation, CancellationToken token,
        Func<SqlConnection, SqlTransaction, Task>? validate = null,
        Func<SqlConnection, SqlTransaction, Task>? beforeLock = null,
        Func<SqlConnection, SqlTransaction, TResult, Task>? beforeCommit = null,
        Func<TResult, bool>? shouldSave = null,
        Func<SqlServerWorkflowRecords, CancellationToken, Task>? load = null,
        bool exclusive = true) =>
        TransactionAsync(async (connection, transaction, records, ct) =>
        {
            if (beforeLock is not null) await beforeLock(connection, transaction).ConfigureAwait(false);
            if (load is null) await records.LoadAsync(SqlServerWorkflowRecords.Active, ct).ConfigureAwait(false);
            else await load(records, ct).ConfigureAwait(false);
            var engine = records.Open(timeProvider);
            if (validate is not null) await validate(connection, transaction).ConfigureAwait(false);
            var result = await operation(engine).ConfigureAwait(false);
            if (beforeCommit is not null) await beforeCommit(connection, transaction, result).ConfigureAwait(false);
            if (shouldSave is null || shouldSave(result))
                await records.SaveAsync(engine.Capture(), ct).ConfigureAwait(false);
            return result;
        }, token, exclusive);

    private Task<TResult> ObserveAsync<TResult>(Func<SqlServerWorkflowStateEngine, Task<TResult>> operation,
        CancellationToken token, string family, string? key = null) =>
        TransactionAsync(async (_, _, records, ct) =>
        {
            if (key is not null) await records.KeysAsync([(family, key)], ct).ConfigureAwait(false);
            else await records.LoadAsync(family, ct).ConfigureAwait(false);
            return await operation(records.Open(timeProvider)).ConfigureAwait(false);
        }, token);

    private Task<InboxAcceptanceCommitResult> AdmitAsync(InboxAcceptance acceptance, string? start,
        Func<SqlServerWorkflowStateEngine, Task<InboxAcceptanceCommitResult>> operation, CancellationToken token) =>
        TransactionAsync(async (_, _, records, ct) =>
        {
            await records.LoadAcceptanceAsync(acceptance, start, ct).ConfigureAwait(false);
            // Use the same provider rules to identify the exact recipient routes and
            // whether this admission consumes a sequence. No changes are persisted here.
            var preview = records.Open(timeProvider);
            var decision = await operation(preview).ConfigureAwait(false);
            if (decision.Disposition != InboxAcceptanceCommitDisposition.Accepted) return decision;
            await records.LoadAdmissionRoutesAsync(preview.Capture(), ct).ConfigureAwait(false);
            var engine = records.Open(timeProvider);
            var result = await operation(engine).ConfigureAwait(false);
            await records.SaveAsync(engine.Capture(), ct).ConfigureAwait(false);
            return result;
        }, token);

    private Task<IReadOnlyList<OrcaCore.Abstractions.Durable.WorkflowEvent>> TailAsync(
        Guid instance, long after, CancellationToken token) =>
        TransactionAsync<IReadOnlyList<OrcaCore.Abstractions.Durable.WorkflowEvent>>(async (_, _, records, ct) =>
        {
            await using var command = records.Command($"""
                declare @head bigint=coalesce((select stream_version
                    from {Prefix}orcacore_stream_heads with (repeatableread) where instance_id=@id),0);
                select @head;
                select stream_version,event_type,payload
                from {Prefix}orcacore_stream_events
                where instance_id=@id and stream_version>@after and stream_version<=@head order by stream_version
                """);
            command.Parameters.AddWithValue("@id", instance);
            command.Parameters.AddWithValue("@after", after);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidDataException("Missing head result.");
            var head = reader.GetInt64(0);
            if (!await reader.NextResultAsync(ct).ConfigureAwait(false)) throw new InvalidDataException("Missing tail result.");
            var result = new List<OrcaCore.Abstractions.Durable.WorkflowEvent>();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.GetInt64(0) != ++after)
                    throw new InvalidDataException("Non-contiguous workflow tail.");
                result.Add(new PersistedWorkflowEvent(reader.GetString(1), reader.GetString(2)).Restore());
            }
            if (after < head) throw new InvalidDataException("The workflow tail ends before its durable head.");
            return result;
        }, token);
}
