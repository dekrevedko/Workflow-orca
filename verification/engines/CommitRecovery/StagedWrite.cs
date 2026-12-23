using System.Data.Common;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace CommitRecovery;

// Installed only in the disposable container, after the last clean read.
// The trigger sleeps inside the provider transaction after the physical write.
internal static class StagedWrite
{
    private static async Task<object?> ExecuteAsync(bool postgres, string connection, string pg, string sql,
        CancellationToken token)
    {
        await using DbConnection db = postgres ? new NpgsqlConnection(connection) : new SqlConnection(connection);
        await db.OpenAsync(token);
        await using var command = db.CreateCommand();
        command.CommandText = postgres ? pg : sql;
        return await command.ExecuteScalarAsync(token);
    }

    internal static async Task InstallAsync(bool postgres, string connection, CancellationToken token, bool delivery = false) =>
        await ExecuteAsync(postgres, connection, """
            CREATE FUNCTION hold_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM pg_sleep(120); RETURN NEW; END $$;
            CREATE TRIGGER hold_commit AFTER INSERT OR UPDATE ON public.orcacore_checkpoints
                FOR EACH ROW EXECUTE FUNCTION hold_commit();
            """.Replace("orcacore_checkpoints", delivery ? "orcacore_outbox" : "orcacore_checkpoints"), $"""
            CREATE TRIGGER commit_recovery.hold_commit ON commit_recovery.orcacore_workflow_records
                AFTER INSERT, UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE family = '{(delivery ? "outbox" : "checkpoint")}')
                    WAITFOR DELAY '00:02:00';
            END
            """, token);

    internal static async Task WaitAsync(bool postgres, string connection, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        while (await ExecuteAsync(postgres, connection, """
            SELECT 1 FROM pg_stat_activity WHERE datname = current_database()
                AND wait_event = 'PgSleep' AND xact_start IS NOT NULL AND state = 'active'
            """, """
            SELECT 1 FROM sys.dm_exec_requests WHERE database_id = DB_ID()
                AND wait_type = 'WAITFOR' AND open_transaction_count > 0
            """, deadline.Token) is not 1)
            await Task.Delay(50, deadline.Token);
    }

    internal static async Task RemoveAsync(bool postgres, string connection, CancellationToken token, bool delivery = false) =>
        await ExecuteAsync(postgres, connection, """
            DROP TRIGGER hold_commit ON public.orcacore_checkpoints;
            DROP FUNCTION hold_commit();
            """.Replace("orcacore_checkpoints", delivery ? "orcacore_outbox" : "orcacore_checkpoints"), "DROP TRIGGER commit_recovery.hold_commit", token);
}
