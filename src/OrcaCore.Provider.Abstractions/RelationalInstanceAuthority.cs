using System.Data;
using System.Data.Common;
using System.Text.Json;

namespace OrcaCore.Abstractions.Providers;

// All SQL identifiers come from provider-owned constants or the provider's quoted schema.
// The state transition is shared with InMemory. The lock and the workflow append share a transaction.
internal sealed partial class RelationalInstanceAuthority(
    Func<CancellationToken, ValueTask<DbConnection>> open,
    string prefix,
    bool postgres,
    InstanceAuthorityClock clock, WorkflowCatalogIncarnation? pinned = null)
{
    private readonly string table = prefix + "orcacore_instance_authority";
    private readonly string store = prefix + "orcacore_execution_store";
    // Even metadata-only governance writes must reject incompatible or rotated stores.
    // Lock the store before any authority, stream or partition key.
    internal async Task VerifyStoreAsync(DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        var guard = pinned ?? throw new InvalidOperationException("Missing provider identity guard.");
        if (!postgres)
        {
            guard.Verify(await SqlServerTransactionLocks.PinAsync(connection, transaction, prefix, token).ConfigureAwait(false));
            return;
        }
        await using var command = Command(connection, transaction,
            $"select incarnation from {store} where protocol=2 for share");
        guard.Verify(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
    }

    private string NowSql => postgres ? "clock_timestamp()" : "sysdatetimeoffset()";

    private static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql,
        params (string Key, object? Value)[] args)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 5;
        command.CommandText = sql;
        foreach (var (key, value) in args)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = key;
            parameter.Value = value ?? DBNull.Value;
            if (value is null) parameter.DbType = DbType.DateTimeOffset;
            command.Parameters.Add(parameter);
        }
        return command;
    }

    internal async ValueTask<DateTimeOffset> TimeAsync(DbConnection connection, DbTransaction? transaction, CancellationToken token)
    {
        if (clock.TestUtcNow is { } test) return test();
        await using var command = Command(connection, transaction, "select " + NowSql);
        var value = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        return ToUtc(value!);
    }

    private static DateTimeOffset ToUtc(object value) => value is DateTime utc
        ? new DateTimeOffset(utc, TimeSpan.Zero)
        : ((DateTimeOffset)value).ToUniversalTime();

    internal async ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token)
    {
        await using var connection = await open(token).ConfigureAwait(false);
        await using var transaction = postgres ? null :
            await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
        if (transaction is not null) await VerifyStoreAsync(connection, transaction, token).ConfigureAwait(false);
        return await TimeAsync(connection, transaction, token).ConfigureAwait(false);
    }

    internal async ValueTask<IReadOnlyList<Guid>> DiscoverAsync(int limit, CancellationToken token, Guid? after)
    {
        await using var connection = await open(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
        await VerifyStoreAsync(connection, transaction, token).ConfigureAwait(false);
        var now = await TimeAsync(connection, transaction, token).ConfigureAwait(false);
        await ReconcileDueAsync(connection, transaction, now, after, limit, token).ConfigureAwait(false);
        // A writer holding one of these waits also holds its authority or will change
        // it next. Waiting for it here while the authority is read can deadlock.
        var skip = postgres ? "" : " with (readpast,readcommittedlock)";
        var due = $"(a.recover_at <= @now or exists (select 1 from {waits} w{skip} where w.instance_id=a.instance_id and w.due_at<=@now))";
        var query = postgres
            ? $"select instance_id from {table} a where {due} and instance_id > @after " +
              "order by instance_id limit @limit for update skip locked"
            : $"select top (@limit) instance_id from {table} a with (readpast,readcommittedlock) " +
              $"where {due} and instance_id > @after order by instance_id";
        await using var command = Command(connection, transaction, query, ("now", now), ("limit", limit),
            ("after", after ?? Guid.Empty));
        var instances = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false)) instances.Add(reader.GetGuid(0));
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return instances;
    }

    internal async ValueTask<T> UpdateAsync<T>(Guid instance, Func<InstanceAuthority, DateTimeOffset, T> apply, CancellationToken token)
    {
        await using var connection = await open(token).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
        var (row, now) = await LockAsync(connection, transaction, instance, token).ConfigureAwait(false);
        var result = apply(row, now);
        await SaveAsync(connection, transaction, row, token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return result;
    }

    internal async Task LockProjectionImportAsync(DbConnection connection, DbTransaction transaction,
        ProjectionWrite[] operations, CancellationToken token)
    {
        foreach (var instance in WorkflowWriteSet.ImportTargets(operations))
        {
            var (row, _) = await LockAsync(connection, transaction, instance, token).ConfigureAwait(false);
            WorkflowWriteSet.RequireUnmanaged(row);
        }
    }

    internal async ValueTask<(InstanceAuthority Row, DateTimeOffset Now)> LockAsync(
        DbConnection connection, DbTransaction transaction, Guid instance, CancellationToken token)
    {
        InstanceAuthority row;
        bool initialize;
        DateTimeOffset? lockedAt = null;
        if (postgres)
        {
            // A concurrent inserter can win the unique key. Use a second
            // READ COMMITTED statement after that conflict resolves, in
            // the same request. Only our own insert may initialize a row.
            // Keep time in a third statement. A timestamp in the locking
            // SELECT could be evaluated before it finishes waiting.
            await using var command = Command(connection, transaction, $"""
                insert into {table} (instance_id) values (@id) on conflict do nothing returning 1;
                select payload, (select incarnation from {store} where protocol=2)
                from {table} where instance_id=@id for update;
                select clock_timestamp()
                """, ("id", instance));
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            var created = await reader.ReadAsync(token).ConfigureAwait(false);
            if (!await reader.NextResultAsync(token).ConfigureAwait(false) ||
                !await reader.ReadAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("Missing instance authority.");
            (row, initialize) = ReadAuthority(reader, instance, created);
            if (!await reader.NextResultAsync(token).ConfigureAwait(false) ||
                !await reader.ReadAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("Missing provider time after locking instance authority.");
            if (!initialize && clock.TestUtcNow is null) lockedAt = ToUtc(reader.GetValue(0));
        }
        else
        {
            await VerifyStoreAsync(connection, transaction, token).ConfigureAwait(false);
            await SqlServerTransactionLocks.ReserveAsync(connection, transaction, store, "aggregate",
                instance.ToString("D"), token).ConfigureAwait(false);
            // The aggregate reservation covers absence as well as presence.
            // Avoid a serializable range lock across unrelated streams.
            var claim = $"if not exists (select 1 from {table} with (readcommittedlock,forceseek) where instance_id=@id) " +
                $"begin insert into {table} (instance_id) values (@id); select 1; end";
            bool created;
            await using (var insert = Command(connection, transaction, claim, ("id", instance)))
                created = await insert.ExecuteScalarAsync(token).ConfigureAwait(false) is 1;
            var sql = $"select payload, (select incarnation from {store} where protocol=2) " +
                $"from {table} with (updlock,holdlock,forceseek) where instance_id=@id";
            await using var read = Command(connection, transaction, sql, ("id", instance));
            await using var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("Missing instance authority.");
            (row, initialize) = ReadAuthority(reader, instance, created);
        }
        // Even a rejected cold governance proposal can commit the lock row
        // without validating its fence. Keep this inert epoch-zero row restorable.
        if (initialize) await SaveAsync(connection, transaction, row, token).ConfigureAwait(false);
        return (row, lockedAt ?? await TimeAsync(connection, transaction, token).ConfigureAwait(false));
    }

    private (InstanceAuthority Row, bool Initialize) ReadAuthority(DbDataReader reader, Guid instance, bool created)
    {
        if (reader.IsDBNull(1)) throw new InvalidDataException("Unsupported workflow ownership protocol.");
        var incarnation = reader.GetGuid(1);
        pinned?.Verify(incarnation);
        var initialize = reader.IsDBNull(0);
        if (initialize && !created)
            throw new InvalidDataException("Existing execution authority has no persisted payload.");
        var row = initialize
            ? new InstanceAuthority { Instance = instance, Store = incarnation }
            : JsonSerializer.Deserialize(reader.GetString(0), InstanceAuthorityJson.Default.InstanceAuthority)
              ?? throw new InvalidDataException("Invalid execution authority.");
        if (row.Store != incarnation || row.Instance != instance)
            throw new InvalidDataException("Wrong execution store incarnation or workflow stream.");
        return (row, initialize);
    }

    internal async ValueTask SaveAsync(DbConnection connection, DbTransaction transaction, InstanceAuthority row,
        CancellationToken token, (byte[] Key, string Payload)? budget = null)
    {
        var update = $"update {table} set payload=@payload, recover_at=@wake where instance_id=@id";
        var payload = JsonSerializer.Serialize(row, InstanceAuthorityJson.Default.InstanceAuthority);
        var due = row.NextRecoveryAt?.ToUniversalTime();
        await using var save = budget is { } pending
            ? Command(connection, transaction,
                $"update {budgets} set payload=@budget where resource_key=@key; " + update,
                ("key", pending.Key), ("budget", pending.Payload),
                ("payload", payload), ("wake", due), ("id", row.Instance))
            : Command(connection, transaction, update, ("payload", payload), ("wake", due), ("id", row.Instance));
        if (await save.ExecuteNonQueryAsync(token).ConfigureAwait(false) != (budget.HasValue ? 2 : 1))
            throw new InvalidOperationException("Execution authority changed during the transaction.");
        if (row.ReleasedResources is not null)
            await WakeHeadsAsync(connection, transaction, row, token).ConfigureAwait(false);
    }
}
