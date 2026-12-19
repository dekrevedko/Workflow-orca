using Npgsql;

namespace OrcaCore.Providers.PostgreSql;

// The registry is synchronous. Bind a staged catalog in one transaction before
// exposing any of its handles. Direct registrations use the same operation.
internal sealed class PostgreSqlDefinitionCatalog(NpgsqlDataSource source, PostgreSqlWorkflowStore store)
{
    // The registry serializes catalog changes independently of workflow starts.
    private readonly HashSet<(Guid, int, string)> committed = [];

    internal (int Index, string Existing)? Bind((Guid Id, int Version, string Fingerprint)[] definitions)
    {
        if (definitions.Length == 0 || definitions.All(committed.Contains)) return null;

        // Registration must outlive any caller-owned transaction.
        using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress);
        // The first registry resolution can precede IHostedService.StartAsync.
        // Even registration without a running host must check the schema journal.
        if (committed.Count == 0)
            store.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();

        using var connection = source.OpenConnection();
        using var transaction = connection.BeginTransaction();
        // A common order prevents cycles for overlapping catalogs. Two statements
        // give READ COMMITTED a fresh snapshot after a concurrent insert wins.
        foreach (var i in Enumerable.Range(0, definitions.Length)
                     .OrderBy(i => definitions[i].Id).ThenBy(i => definitions[i].Version))
        {
            var (id, version, fingerprint) = definitions[i];
            using var insert = new NpgsqlCommand("""
                insert into orcacore_definition_bindings (definition_id, definition_version, fingerprint)
                values (@id, @version, @fingerprint)
                on conflict (definition_id, definition_version) do nothing
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("version", version);
            insert.Parameters.AddWithValue("fingerprint", fingerprint);
            if (insert.ExecuteNonQuery() == 1) continue;

            using var read = new NpgsqlCommand("""
                select fingerprint from orcacore_definition_bindings
                where definition_id = @id and definition_version = @version
                """, connection, transaction);
            read.Parameters.AddWithValue("id", id);
            read.Parameters.AddWithValue("version", version);
            var existing = (string?)read.ExecuteScalar()
                ?? throw new InvalidOperationException("The durable definition binding disappeared.");
            if (existing != fingerprint) return (i, existing);
        }

        transaction.Commit();
        committed.UnionWith(definitions);
        return null;
    }
}
