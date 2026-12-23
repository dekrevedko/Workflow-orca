using Microsoft.Data.SqlClient;
using OrcaCore.Providers.SqlServer.Internal;

namespace OrcaCore.Providers.SqlServer.Tests;

// Only session A enters the trigger. Identify its actual waiting transaction before issuing
// B, then distinguish a completed B from a SQL lock wait on A. A timeout proves neither.
internal sealed class SqlServerTransactionBarrier(string connectionString, string schema)
{
    internal enum Phase { AuthorityInsert, WorkflowAppend, PoolUpdate }

    internal string Writer => Tagged("writer");
    internal string Peer => Tagged("peer");

    private string Tagged(string role) => new SqlConnectionStringBuilder(connectionString)
        { ApplicationName = $"{schema}-{role}" }.ConnectionString;

    internal async Task<(TFirst First, TSecond Second, string? Wait)> RunAsync<TFirst, TSecond>(
        Phase phase, Func<Task<TFirst>> startFirst, Func<Task<TSecond>> startSecond, CancellationToken token)
    {
        await using var controller = new SqlConnection(connectionString);
        await controller.OpenAsync(token);
        var target = phase switch
        {
            Phase.AuthorityInsert => "orcacore_instance_authority] after insert",
            Phase.WorkflowAppend => "orcacore_stream_events] after insert",
            Phase.PoolUpdate => "orcacore_provider_state] after update",
            _ => throw new ArgumentOutOfRangeException(nameof(phase))
        };
        var condition = phase switch
        {
            Phase.WorkflowAppend => "and exists(select 1 from inserted where stream_version=1)",
            Phase.PoolUpdate => "and exists(select 1 from inserted where state_key=N'resource-pools')",
            _ => ""
        };
        var barrier = $"pause-{schema}";
        await using var create = new SqlCommand($"""
            create trigger [{schema}].[pause_writer] on [{schema}].[{target} as
            begin
                set nocount on;
                if app_name() = '{schema}-writer' {condition}
                begin
                    declare @r int;
                    exec @r = sys.sp_getapplock @Resource='{barrier}', @LockMode='Exclusive',
                        @LockOwner='Transaction', @LockTimeout=5000;
                    if @r < 0 throw 51000, 'Test writer barrier timed out', 1;
                end
            end
            """, controller);
        await create.ExecuteNonQueryAsync(token);
        Task<TFirst>? first = null;
        Task<TSecond>? second = null;
        string? wait;
        try
        {
            await using var gate = (SqlTransaction)await controller.BeginTransactionAsync(token);
            await SqlServerSchema.AcquireTransactionLockAsync(controller, gate, barrier, token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));

            async Task<(int Session, string? Wait)> ObserveAsync(Task operation, string role, int blocker)
            {
                await using var query = new SqlCommand("""
                    select r.session_id, concat(r.wait_type, '/', left(r.wait_resource, 3),
                        case when s.program_name like '%-peer' then concat(' ',
                            substring(t.text,r.statement_start_offset/2+1,
                            (case r.statement_end_offset when -1 then datalength(t.text) else r.statement_end_offset end
                            -r.statement_start_offset)/2+1)) else '' end)
                    from sys.dm_exec_requests r join sys.dm_exec_sessions s on r.session_id=s.session_id
                    cross apply sys.dm_exec_sql_text(r.sql_handle) t
                    where s.program_name=@name and r.blocking_session_id=@blocker and r.wait_type like 'LCK_M_%'
                    """, controller, gate);
                query.Parameters.AddWithValue("@name", $"{schema}-{role}");
                query.Parameters.AddWithValue("@blocker", blocker);
                while (!operation.IsCompleted)
                {
                    await using (var reader = await query.ExecuteReaderAsync(deadline.Token))
                    {
                        if (await reader.ReadAsync(deadline.Token))
                            return (reader.GetInt16(0), reader.GetString(1));
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, deadline.Token);
                }
                await operation;
                return (0, null);
            }

            first = startFirst();
            var paused = await ObserveAsync(first, "writer", controller.ServerProcessId);
            if (paused.Wait != "LCK_M_X/APP")
                throw new InvalidOperationException($"Missing {phase} barrier. Observed {paused.Wait ?? "completion"}.");
            second = startSecond();
            wait = (await ObserveAsync(second, "peer", paused.Session)).Wait;
        }
        finally
        {
            // Disposing the gate above rolls back only the controller's lock, releasing A.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await Task.WhenAll(first ?? Task.CompletedTask, second ?? Task.CompletedTask).WaitAsync(cleanup.Token);
            }
            finally
            {
                await using var drop = new SqlCommand($"drop trigger if exists [{schema}].[pause_writer]", controller);
                await drop.ExecuteNonQueryAsync(cleanup.Token);
            }
        }
        return (await first, await second, wait);
    }
}
