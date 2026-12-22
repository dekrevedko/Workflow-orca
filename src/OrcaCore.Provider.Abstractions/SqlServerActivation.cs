using System.Data;
using System.Data.Common;

namespace OrcaCore.Abstractions.Providers;

// The SDK-free relational ports and SQL Server adapter must pin the same marker in the caller's
// transaction. Scope this to SQL Server. PostgreSQL does not use this conversion protocol.
internal static class SqlServerActivation
{
    internal const string JournalDigest = "fe11115a35ad36bc8f9062765ef550f3ec5568e5f9bd90419ce75850ae7a3dff";

    internal const string ShapeDigest = "66eabd544f937b698592069d1e6a080f234a97f81cc5c2c4c34b9cc4dc70fefb";

    // Fixed-width components bind even a copied marker to the verified store. This checksum detects
    // drift, not a privileged administrator rewriting the whole proof. Conversion requires writer exclusion.
    internal const string Seal = """
        hashbytes('SHA2_256', convert(binary(16), a.incarnation) + convert(binary(4), a.target_object)
            + hashbytes('SHA2_256', a.target_schema) + hashbytes('SHA2_256', a.target_database)
            + a.journal_digest + a.shape_digest
            + case when a.source_incarnation is null then 0x00 else
                0x01 + convert(binary(16), a.source_incarnation) + a.source_digest + a.reconciliation_digest end)
        """;

    internal static async Task<Guid> RequireAsync(DbConnection connection, DbTransaction? transaction,
        string prefix, CancellationToken token, bool backup = false)
    {
        await using var command = Pin(connection, transaction, prefix, backup);
        return Verified(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
    }

    internal static Guid Require(DbConnection connection, DbTransaction? transaction, string prefix)
    {
        using var command = Pin(connection, transaction, prefix, false);
        return Verified(command.ExecuteScalar());
    }

    private static Guid Verified(object? value) => value is Guid id && id != Guid.Empty
        ? id : throw new InvalidOperationException("Missing or incompatible SQL Server workflow activation.");

    private static DbCommand Pin(DbConnection connection, DbTransaction? transaction, string prefix, bool backup)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 5;
        // A protected read-only copy for DAG repair must retain the original marker and inventory.
        // It cannot authorize writes at the copy's coordinates.
        var location = backup ? "" : """
            and a.target_object = object_id(@marker, N'U')
            and convert(varbinary(256), a.target_schema) = convert(varbinary(256), object_schema_name(a.target_object))
            and convert(varbinary(256), a.target_database) = convert(varbinary(256), db_name())
            """;
        command.CommandText = $"""
            select s.incarnation
            from {prefix}orcacore_execution_store s with (holdlock)
            join {prefix}orcacore_activation a with (holdlock) on a.singleton=s.singleton and a.incarnation=s.incarnation
            cross join {prefix}orcacore_migrations m with (holdlock)
            where s.singleton=1 and s.protocol=2 and a.seal={Seal}
              and a.journal_digest=0x{JournalDigest} and a.shape_digest=0x{ShapeDigest}
              and convert(varbinary(400), m.migration_id)=convert(varbinary(400), N'001_initial')
              and convert(binary(64), m.content_digest)=convert(binary(64), '{JournalDigest}')
              and (select count_big(*) from {prefix}orcacore_migrations with (holdlock))=1
              {location}
            """;
        if (!backup)
        {
            var marker = command.CreateParameter();
            marker.ParameterName = "@marker";
            marker.DbType = DbType.String;
            marker.Value = prefix + "orcacore_activation";
            command.Parameters.Add(marker);
        }
        return command;
    }
}
