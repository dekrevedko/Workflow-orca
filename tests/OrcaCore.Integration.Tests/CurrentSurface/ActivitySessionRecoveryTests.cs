using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class ActivitySessionRecoveryTests
{
    [Fact]
    public async Task Issue90_IdleProviderSessionLossAllowsSameKeyRecoveryForAnUnrelatedStart()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(40));
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Then<Post>().End(s => s.Value).Build();
        var post = new Post();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(post);
        var worker = new NpgsqlConnectionStringBuilder(db.GetConnectionString()) { ApplicationName = "idle-owner" };
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(worker.ConnectionString, "public"));
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
        using var host = builder.Build();
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        try
        {
            var first = (await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("one"), ct)).GetHandleOrThrow();
            Assert.Equal(1, await first.WaitForOutputAsync(ct));
            await using var observer = new NpgsqlConnection(db.GetConnectionString());
            await observer.OpenAsync(ct);
            await using var returned = new NpgsqlCommand("""
                select count(*) from orcacore_instance_authority, jsonb_each(payload::jsonb -> 'Activity') activity
                where instance_id = @id and activity.value ->> 'Returned' is not null
                """, observer);
            returned.Parameters.AddWithValue("id", first.InstanceId.Value);
            Assert.Equal(1L, await returned.ExecuteScalarAsync(ct));
            await KillProviderSessionAsync(observer, worker.ApplicationName!, ct);
            // A lost pooled session can surface on the next database operation.
            // Reuse the same public key after a lost response to detect any replay.
            var key = StartIdempotencyKey.Create("two");
            async Task VerifySecondAsync()
            {
                var second = (await handle.StartOrGetAsync(2, key, ct)).GetHandleOrThrow();
                Assert.Equal(2, await second.WaitForOutputAsync(ct));
                Assert.Equal(second.InstanceId, (await handle.StartOrGetAsync(2, key, ct)).GetHandleOrThrow().InstanceId);
            }
            try { await VerifySecondAsync(); }
            catch (NpgsqlException error) when (error.IsTransient) { await VerifySecondAsync(); }
            Assert.Equal(2, post.Entries);
        }
        finally { await host.StopAsync(ct); }
    }

    private static async Task KillProviderSessionAsync(NpgsqlConnection observer, string worker, CancellationToken ct)
    {
        // Select one real backend in the provider pool, never the observer.
        await using var kill = new NpgsqlCommand("""
            select pg_terminate_backend(pid, 3000) from pg_stat_activity
            where datname = current_database() and application_name = @worker and state = 'idle'
            order by state_change desc limit 1
            """, observer);
        kill.Parameters.AddWithValue("worker", worker);
        while (await kill.ExecuteScalarAsync(ct) is not true)
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, ct);
    }

    private sealed class Post : IStep<int>
    {
        public int Entries;
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Entries);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
