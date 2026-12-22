using System.Data;
using Microsoft.Data.SqlClient;
using OrcaCore.Providers.SqlServer.Internal;

namespace OrcaCore.Providers.SqlServer.Tests;

// Populate the same keyed representation directly for large adversarial populations.
// No startup, claim or production selection behavior is replaced by this fixture.
internal static class SqlServerTestRecords
{
    internal static async Task ImportAsync(SqlServerStateDocumentStore store, SqlServerWorkflowStateEngine engine,
        CancellationToken token)
    {
        await using var connection = new SqlConnection(store.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        var prefix = SqlServerSchema.QuoteSchema(store.Schema) + ".";
        var records = new SqlServerWorkflowRecords(connection, transaction, prefix);
        var snapshot = engine.Capture();
        await records.ImportAsync(snapshot, token);
        var last = snapshot.Outbox.Select(r => r.WorkerTurn).DefaultIfEmpty().Max();
        if (last > 0)
        {
            await using var advance = records.Command("""
                declare @first sql_variant;
                exec sys.sp_sequence_get_range @sequence_name=@name,@range_size=@size,@range_first_value=@first output;
                """);
            advance.Parameters.AddWithValue("@name", prefix + "orcacore_worker_turn");
            advance.Parameters.AddWithValue("@size", last);
            await advance.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
    }

    internal static async Task<SqlServerWorkflowStateEngine.StateSnapshot> ReadAsync(SqlServerStateDocumentStore store,
        CancellationToken token)
    {
        await using var connection = new SqlConnection(store.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var snapshot = await SqlServerWorkflowRecords.ReadAllAsync(connection, transaction,
            SqlServerSchema.QuoteSchema(store.Schema) + ".", token);
        await transaction.CommitAsync(token);
        return snapshot;
    }

    internal static async Task<string> FrameAsync(SqlServerStateDocumentStore store, CancellationToken token)
    {
        await using var connection = new SqlConnection(store.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand($"""
            select * from [{store.Schema}].orcacore_workflow_records order by ordinal for json path, include_null_values
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(token);
        var text = new System.Text.StringBuilder();
        while (await reader.ReadAsync(token)) text.Append(reader.GetString(0));
        return text.ToString();
    }

    internal static async Task ChangeWorkAsync(SqlServerStateDocumentStore store, string mutation, Guid other,
        CancellationToken token)
    {
        await using var connection = new SqlConnection(store.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand($"""
            declare @later datetimeoffset(7)=dateadd(day,1,sysdatetimeoffset());
            with items as (select *, row_number() over(order by ordinal) as rn
                from [{store.Schema}].orcacore_workflow_records where family='outbox')
            update items set {mutation}
            """, connection);
        command.Parameters.AddWithValue("@other", other);
        await command.ExecuteNonQueryAsync(token);
    }
}
