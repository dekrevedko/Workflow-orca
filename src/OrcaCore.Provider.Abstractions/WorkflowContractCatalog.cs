using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Transactions;

namespace OrcaCore.Abstractions.Providers;

// Registration is synchronous, including hosts that only perform callback ingress.
// A provider instance is pinned to one storage incarnation. Bind([]) checks readiness.
internal interface IWorkflowContractCatalog
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Guid Incarnation { get; }
    WorkflowCatalogConflict? Bind(IReadOnlyList<WorkflowCatalogEntry> entries);
    string? Read(string key);
}

internal sealed record WorkflowCatalogConflict(int Index, string Existing);
internal sealed class WaitContractMismatchException : Exception;

internal sealed record WorkflowCatalogEntry(string Key, string Canonical)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrEmpty(Key);
        ArgumentException.ThrowIfNullOrEmpty(Canonical);
        if (Canonical.Contains('\0'))
            throw new ArgumentException("Canonical contract text must escape null characters.", nameof(Canonical));
        _ = StrictUtf8.GetByteCount(Canonical);
    }

    // Snapshot and validate before locks. Stable ordering makes the conflict index
    // refer to the caller's original batch, also for repeated keys in that batch.
    internal static (WorkflowCatalogEntry Entry, int Index)[] Ordered(IReadOnlyList<WorkflowCatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var ordered = entries.Select((entry, index) =>
        {
            ArgumentNullException.ThrowIfNull(entry);
            entry.Validate();
            return (Entry: entry, Index: index);
        }).OrderBy(pair => pair.Entry.Key, StringComparer.Ordinal);
        return ordered.ToArray();
    }
}

// Binary coordinates preserve ordinal equality regardless of database collation,
// padded comparisons, embedded zeroes, or relational index key size limits.
internal sealed class WorkflowCatalogKey
{
    internal WorkflowCatalogKey(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        Bytes = new byte[checked(key.Length * sizeof(char))];
        for (var i = 0; i < key.Length; ++i)
            BinaryPrimitives.WriteUInt16LittleEndian(Bytes.AsSpan(i * sizeof(char)), key[i]);
        Digest = SHA256.HashData(Bytes);
    }

    internal byte[] Bytes { get; }
    internal byte[] Digest { get; }
    internal string Reservation => Convert.ToHexString(Digest);

    internal void Verify(byte[] stored)
    {
        if (!Bytes.AsSpan().SequenceEqual(stored))
            throw new InvalidDataException("The contract lookup digest does not identify the exact catalog key.");
    }
}

internal sealed class WorkflowCatalogIncarnation
{
    private readonly Lock gate = new();
    private Guid pinned;

    internal Guid Verify(object? stored)
    {
        if (stored is not Guid id || id == Guid.Empty)
            throw new InvalidDataException("The contract catalog has no valid store incarnation.");
        lock (gate)
        {
            if (pinned == Guid.Empty) pinned = id;
            if (pinned != id)
                throw new InvalidOperationException("The workflow store incarnation changed. Rebuild the provider and re-register the catalog.");
            return id;
        }
    }
}

// All names are fixed provider constants, prefixed only by the provider's quoted schema.
// Use the same incarnation as workflow ownership and recheck it on every operation.
internal sealed class RelationalWorkflowContractCatalog(
    Func<DbConnection> createConnection, Action initialize, string prefix, bool postgres,
    WorkflowCatalogIncarnation? shared = null)
{
    private readonly string bindings = prefix + "orcacore_contract_bindings";
    private readonly string store = prefix + "orcacore_execution_store";
    private readonly WorkflowCatalogIncarnation incarnation = shared ?? new();
    private readonly Lock initializationGate = new();
    private bool initialized;

    private void EnsureSchema()
    {
        lock (initializationGate)
        {
            if (initialized) return;
            initialize();
            initialized = true;
        }
    }

    // Both columns are selected even on readiness probes, so an installation
    // without the new catalog cannot open successfully against a valid journal.
    internal Guid Incarnation => Lookup(null).Id;

    internal string? Read(string key) => Lookup(new WorkflowCatalogKey(key)).Canonical;

    private (Guid Id, string? Canonical) Lookup(WorkflowCatalogKey? key)
    {
        using var scope = new TransactionScope(TransactionScopeOption.Suppress);
        EnsureSchema();
        using var connection = createConnection();
        connection.Open();
        using var transaction = postgres ? null : connection.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);
        if (transaction is not null) incarnation.Verify(SqlServerTransactionLocks.Pin(connection, transaction, prefix));
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var predicate = key is null ? "1=0" : "b.key_digest=@digest";
        command.CommandText = $"""
            select s.incarnation, b.key_bytes, b.canonical
            from {store} s left join {bindings} b on {predicate}
            where s.protocol=2
            """;
        if (key is not null) Add(command, "digest", key.Digest);
        using var reader = command.ExecuteReader();
        var id = incarnation.Verify(reader.Read() ? reader.GetValue(0) : null);
        if (key is null || reader.IsDBNull(1)) return (id, null);
        key.Verify((byte[])reader.GetValue(1));
        return (id, reader.GetString(2));
    }

    private string PostgreSqlPin => $"select incarnation from {store} where protocol=2 for share";

    // Bind and wait installation take exactly the same lock, whether or not the row exists.
    // A PostgreSQL advisory hash collision serializes the two decisions. Only exact stored
    // key bytes and the canonical value can establish equality.
    private DbCommand Reservation(DbConnection connection, DbTransaction transaction, string digest)
    {
        if (!postgres)
            return SqlServerTransactionLocks.Reservation(connection, transaction, bindings, "catalog", digest);
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            select pg_advisory_xact_lock(hashtextextended(@digest, 'orcacore_contract_bindings'::regclass::oid::bigint))
            """;
        Add(command, "digest", digest);
        return command;
    }

    private string ReadBinding => $"select key_bytes, canonical from {bindings}" +
        (postgres ? "" : " with (readcommittedlock,forceseek)") + " where key_digest=@digest";

    // A wait can discover a new event coordinate at runtime. Reserve its absence
    // before the instance lock. Some rejected appends still commit a clock fence,
    // so defer the insert itself until the wait has actually won the append.
    internal async Task<WorkflowCatalogKey?> PrepareWaitAsync(
        DbConnection connection, DbTransaction transaction, WorkflowCatalogEntry entry, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (postgres)
        {
            command.CommandText = PostgreSqlPin;
            incarnation.Verify(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
        }
        else
        {
            incarnation.Verify(await SqlServerTransactionLocks.PinAsync(connection, transaction, prefix, token)
                .ConfigureAwait(false));
        }

        var key = new WorkflowCatalogKey(entry.Key);
        await using (var reserve = Reservation(connection, transaction, key.Reservation))
            await reserve.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        command.CommandText = ReadBinding;
        Add(command, "digest", key.Digest);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return key;
        key.Verify((byte[])reader.GetValue(0));
        if (reader.GetString(1) != entry.Canonical) throw new WaitContractMismatchException();
        return null;
    }

    internal async Task InsertWaitAsync(DbConnection connection, DbTransaction transaction,
        WorkflowCatalogKey key, string canonical, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"insert into {bindings} (key_digest, key_bytes, canonical) values (@digest, @bytes, @canonical)";
        Add(command, "digest", key.Digest);
        Add(command, "bytes", key.Bytes);
        Add(command, "canonical", canonical);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    internal WorkflowCatalogConflict? Bind(IReadOnlyList<WorkflowCatalogEntry> entries)
    {
        var batch = WorkflowCatalogEntry.Ordered(entries).Select(pair =>
            (pair.Entry, pair.Index, Key: new WorkflowCatalogKey(pair.Entry.Key))).ToArray();
        if (batch.Length == 0)
        {
            _ = Incarnation;
            return null;
        }

        // A successful registration must survive rollback of an ambient user transaction.
        using var scope = new TransactionScope(TransactionScopeOption.Suppress);
        EnsureSchema();
        using var connection = createConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (postgres)
        {
            command.CommandText = PostgreSqlPin;
            incarnation.Verify(command.ExecuteScalar());
        }
        else incarnation.Verify(SqlServerTransactionLocks.Pin(connection, transaction, prefix));
        // Order reservations by digest before reading any bindings. Compare in the
        // original catalog order to preserve conflict precedence and duplicate handling.
        foreach (var digest in batch.Select(item => item.Key.Reservation).Distinct(StringComparer.Ordinal)
                     .Order(StringComparer.Ordinal))
        {
            using var reserve = Reservation(connection, transaction, digest);
            reserve.ExecuteNonQuery();
        }
        foreach (var (entry, index, key) in batch)
        {
            command.Parameters.Clear();
            command.CommandText = ReadBinding;
            Add(command, "digest", key.Digest);
            var existing = Existing(command, key);
            if (existing is null)
            {
                command.CommandText = $"insert into {bindings} (key_digest, key_bytes, canonical) values (@digest, @bytes, @canonical)" +
                    (postgres ? " on conflict (key_digest) do nothing" : "");
                Add(command, "bytes", key.Bytes);
                Add(command, "canonical", entry.Canonical);
                if (command.ExecuteNonQuery() == 1) continue;

                // A concurrent PostgreSQL insert won. READ COMMITTED takes a
                // fresh snapshot for this statement, including the winning row.
                command.Parameters.Clear();
                command.CommandText = ReadBinding;
                Add(command, "digest", key.Digest);
                existing = Existing(command, key) ?? throw new InvalidDataException("The contract binding disappeared.");
            }

            if (existing != entry.Canonical) return new(index, existing);
        }

        transaction.Commit();
        return null;
    }

    private static string? Existing(DbCommand command, WorkflowCatalogKey key)
    {
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        key.Verify((byte[])reader.GetValue(0));
        return reader.GetString(1);
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = value is byte[] ? DbType.Binary : DbType.String;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
