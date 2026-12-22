using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class RemoteCancellationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "DR-AC-025")]
    public Task Issue90_LiveOwnerRollsBackBeforeCancellationFinalizes(bool remote) =>
        CancelDuringPostAsync(remote, loseSession: false);

    [Fact]
    public Task Issue90_LostDatabaseSessionDoesNotBlockReplacementFinalization() =>
        CancelDuringPostAsync(remote: true, loseSession: true);

    private static async Task CancelDuringPostAsync(bool remote, bool loseSession)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(65));
        var connection = db.GetConnectionString();
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(ct);
        await using (var cmd = new NpgsqlCommand("create table postings(item int, line int, primary key(item,line))", observer))
            await cmd.ExecuteNonQueryAsync(ct);
        async Task<int> RowsAsync()
        {
            await using var cmd = new NpgsqlCommand("select count(*) from postings", observer);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n)
            .ForEach<int, int, int>(_ => new[] { 1, 2, 3, 4, 5, 6 }, ForEachOptions.Create(6, 1),
                i => i.Item, b => b.Then<Post>().Return(s => s.Value))
            .WhenAll((s, _) => s.Value).End(s => s.Value).Build();
        IHost Worker(Post post, string name)
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(post);
            var worker = new NpgsqlConnectionStringBuilder(connection) { ApplicationName = name };
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(worker.ConnectionString, "public"));
            builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
            return builder.Build();
        }

        var live = new Post(connection);
        using var first = Worker(live, "posting-owner");
        await first.StartAsync(ct);
        var handle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var started = Task.Run(async () => await handle.StartOrGetAsync(0, StartIdempotencyKey.Create("invoices"), ct), ct);
        var id = await live.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        var other = new Post(connection);
        using var second = remote ? Worker(other, "posting-replacement") : null;
        try
        {
            if (second is not null) await second.StartAsync(ct);
            var requester = (second ?? first).Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
            var target = await requester.GetInstanceAsync(id, ct);
            Assert.Equal(200, await RowsAsync());
            Assert.Equal(WorkflowCancellationRequestStatus.Requested, await target.RequestCancellationAsync(ct));
            await live.Signalled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await target.GetSnapshotAsync(ct)).Status);
            if (loseSession)
            {
                // A provider session dies while the step still holds an
                // uncommitted transaction. Its durable activity must still drain.
                await KillBlockedObservationAsync(observer, connection, id, ct);
                await using var active = new NpgsqlCommand("""
                    select count(*) from orcacore_instance_authority, jsonb_each(payload::jsonb -> 'Activity') activity
                    where instance_id = @id and activity.value ->> 'Returned' is null
                    """, observer);
                active.Parameters.AddWithValue("id", id.Value);
                Assert.Equal(1L, await active.ExecuteScalarAsync(ct));
            }
            Assert.Equal(WorkflowCancellationRequestStatus.AlreadyRequested, await target.RequestCancellationAsync(ct));
            Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await target.GetSnapshotAsync(ct)).Status);
            live.Release.TrySetResult();
            await live.RolledBack.Task.WaitAsync(ct);
            // Losing activity observation may surface an infrastructure failure
            // to the original caller. The replacement still owns the drain.
            try { await started.WaitAsync(ct); }
            catch (InvalidOperationException error) when (loseSession && error.InnerException is NpgsqlException)
            {
                Assert.Equal("Step activity observation failed.", error.Message);
            }
            while ((await target.GetSnapshotAsync(ct)).Status == WorkflowInstanceStatus.CancellationRequested)
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
            Assert.Equal(WorkflowInstanceStatus.Cancelled, (await target.GetSnapshotAsync(ct)).Status);
            Assert.Equal(200, await RowsAsync());
            Assert.Equal(3, live.Entries);
            Assert.Equal(0, other.Entries);
        }
        finally
        {
            live.Release.TrySetResult();
            other.Release.TrySetResult();
            if (second is not null) await second.StopAsync(ct);
            await first.StopAsync(ct);
        }
    }

    private static async Task KillBlockedObservationAsync(NpgsqlConnection observer, string connection,
        InstanceId id, CancellationToken ct)
    {
        await using var blocker = new NpgsqlConnection(connection);
        await blocker.OpenAsync(ct);
        await using var tx = await blocker.BeginTransactionAsync(ct);
        await using var hold = new NpgsqlCommand(
            "select instance_id from orcacore_instance_authority where instance_id = @id for update", blocker, tx);
        hold.Parameters.AddWithValue("id", id.Value);
        Assert.Equal(id.Value, await hold.ExecuteScalarAsync(ct));
        await using var kill = new NpgsqlCommand("""
            select pg_terminate_backend(pid, 3000) from pg_stat_activity
            where datname = current_database() and application_name = 'posting-owner'
              and wait_event_type = 'Lock' and query like '%orcacore_instance_authority%'
            limit 1
            """, observer);
        while (await kill.ExecuteScalarAsync(ct) is not true)
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
        await tx.RollbackAsync(ct);
    }

    private sealed class Post(string connection) : IStep<int>
    {
        public TaskCompletionSource<InstanceId> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Signalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RolledBack { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Entries;

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Entries);
            await using var sql = new NpgsqlConnection(connection);
            await sql.OpenAsync(token);
            await using var tx = await sql.BeginTransactionAsync(token);
            await using var cmd = new NpgsqlCommand("insert into postings select @item, generate_series(1,100)", sql, tx);
            cmd.Parameters.AddWithValue("item", context.State);
            await cmd.ExecuteNonQueryAsync(token);
            if (context.State == 3)
            {
                Entered.TrySetResult(context.Execution.WorkflowInstanceId);
                try { await Release.Task.WaitAsync(TimeSpan.FromSeconds(25), token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Signalled.TrySetResult();
                    await Release.Task;
                    await tx.RollbackAsync(CancellationToken.None);
                    RolledBack.TrySetResult();
                    throw;
                }
            }
            token.ThrowIfCancellationRequested();
            await tx.CommitAsync(token);
            return new StepResult.Completed();
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
