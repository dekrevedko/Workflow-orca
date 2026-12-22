using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed class SqlServerStateDocumentStore
{
    internal const string WorkflowStateKey = "workflow";
    internal const string ResourcePoolStateKey = "resource-pools";
    internal const string ResourceGovernanceStateKey = "resource-governance";
    private const int PayloadFormat = 2;
    private const int StateKeyMaxLength = 128;
    private const string StateLockPrefix = "orcacore:state:";
    private const string StateTable = "orcacore_provider_state";
    private const string LockTimeout = "set lock_timeout 5000;";
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private readonly SqlServerSchema schemaOwner;
    private readonly string quotedSchema;
    private bool initialized;

    internal SqlServerStateDocumentStore(string connectionString, string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ConnectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;
        Schema = schema;
        quotedSchema = SqlServerSchema.QuoteSchema(schema);
        schemaOwner = new SqlServerSchema(ConnectionString, Schema);
    }

    internal string ConnectionString { get; }

    internal string Schema { get; }

    internal static JsonSerializerOptions JsonOptions { get; } = CreateJsonOptions();

    internal async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref initialized))
        {
            return;
        }

        await initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (initialized)
            {
                return;
            }

            await schemaOwner.InitializeAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref initialized, true);
        }
        finally
        {
            initializationGate.Release();
        }
    }

    internal async Task<TResult> ExecuteAsync<TState, TResult>(
        string stateKey,
        Func<string?, TState> restore,
        Func<TState, Task<TResult>> operation,
        Func<TState, string> capture,
        CancellationToken cancellationToken,
        Func<SqlConnection, SqlTransaction, Task>? validate = null,
        Func<SqlConnection, SqlTransaction, Task>? beforeLock = null,
        Func<SqlConnection, SqlTransaction, TResult, Task>? beforeCommit = null,
        Func<TResult, bool>? shouldSave = null,
        bool outboxOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateKey);
        ArgumentNullException.ThrowIfNull(restore);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(capture);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellationToken = budget.Token;
        var connection = new SqlConnection(ConnectionString);
        return await SqlServerWriteLifetime.ExecuteAsync(
            connection,
            async () =>
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                return (SqlTransaction)await connection
                    .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            },
            async transaction =>
            {
                budget.CancelAfter(OperationBudget);
                await using (var bounds = connection.CreateCommand())
                {
                    bounds.Transaction = transaction;
                    bounds.CommandText = LockTimeout;
                    await bounds.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                if (beforeLock is not null) await beforeLock(connection, transaction).ConfigureAwait(false);
                await SqlServerSchema.AcquireTransactionLockAsync(
                    connection,
                    transaction,
                    StateLockPrefix + Schema + ":" + stateKey,
                    cancellationToken).ConfigureAwait(false);

                if (validate is not null) await validate(connection, transaction).ConfigureAwait(false);
                var payload = await LoadPayloadAsync(
                    connection,
                    transaction,
                    stateKey,
                    cancellationToken,
                    outboxOnly).ConfigureAwait(false);
                var state = restore(payload);
                var result = await operation(state).ConfigureAwait(false);
                if (beforeCommit is not null) await beforeCommit(connection, transaction, result).ConfigureAwait(false);
                if (shouldSave is null || shouldSave(result))
                {
                    await SavePayloadAsync(
                        connection,
                        transaction,
                        stateKey,
                        capture(state),
                        cancellationToken,
                        outboxOnly).ConfigureAwait(false);
                }
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return result;
            }).ConfigureAwait(false);
    }

    internal async Task<TResult> ReadAsync<TState, TResult>(
        string stateKey,
        Func<string?, TState> restore,
        Func<TState, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateKey);
        ArgumentNullException.ThrowIfNull(restore);
        ArgumentNullException.ThrowIfNull(operation);
        var payload = await ReadPayloadAsync(stateKey, cancellationToken).ConfigureAwait(false);
        return await operation(restore(payload)).ConfigureAwait(false);
    }

    internal async Task<string?> ReadPayloadAsync(string stateKey, CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (stateKey == ResourcePoolStateKey) budget.CancelAfter(OperationBudget);
        return await LoadPayloadAsync(connection, null, stateKey, budget.Token).ConfigureAwait(false);
    }

    internal async Task<string?> LoadPayloadAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string stateKey,
        CancellationToken cancellationToken,
        bool outboxOnly = false)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var poolRead = transaction is null && stateKey == ResourcePoolStateKey;
        var lockHint = transaction is not null ? " with (updlock, holdlock)"
            : poolRead ? " with (readcommitted)" : string.Empty;
        var projection = outboxOnly ? "json_query([payload_json], 'strict $.outbox')" : "[payload_json]";
        command.CommandText = (poolRead ? LockTimeout : string.Empty) +
            $"select {projection} from {quotedSchema}.[{StateTable}]{lockHint} where [state_key] = @key;";
        command.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, StateKeyMaxLength) { Value = stateKey });
        // Stream large state documents once. Buffering the entire nvarchar(max) value in
        // SqlClient can repeatedly process earlier packets while the workflow lock is held.
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess |
            CommandBehavior.SingleRow, cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
            await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false)) return null;
        using var text = reader.GetTextReader(0);
        return await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task SavePayloadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string stateKey,
        string payload,
        CancellationToken cancellationToken,
        bool outboxOnly = false)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Selection still holds the normal document lock. A filtered claim
        // writes only the queue it read, leaving all unrelated histories intact.
        command.CommandText = outboxOnly ? $"""
            update {quotedSchema}.[{StateTable}]
            set [state_revision] = [state_revision] + 1,
                [payload_json] = json_modify([payload_json], 'strict $.outbox', json_query(@payload)),
                [updated_at] = sysdatetimeoffset()
            where [state_key] = @key;
            if @@rowcount <> 1 throw 50001, 'Missing workflow outbox', 1;
            """ : $"""
            update {quotedSchema}.[{StateTable}]
            set [state_revision] = [state_revision] + 1,
                [payload_format] = @format,
                [payload_json] = @payload,
                [updated_at] = sysdatetimeoffset()
            where [state_key] = @key;
            if @@rowcount = 0
            begin
                insert into {quotedSchema}.[{StateTable}]
                    ([state_key], [state_revision], [payload_format], [payload_json], [updated_at])
                values (@key, 0, @format, @payload, sysdatetimeoffset());
            end;
            """;
        command.Parameters.Add(new SqlParameter("@key", SqlDbType.NVarChar, StateKeyMaxLength) { Value = stateKey });
        command.Parameters.Add(new SqlParameter("@format", SqlDbType.Int) { Value = PayloadFormat });
        command.Parameters.Add(new SqlParameter("@payload", SqlDbType.NVarChar, -1) { Value = payload });
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static JsonSerializerOptions CreateJsonOptions()
        => new(JsonSerializerDefaults.Web);
}
