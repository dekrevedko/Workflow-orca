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
    public async Task Issue90_ReplacingAnIdleLockSessionDoesNotFailAnUnrelatedStart()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Then<Post>().End(s => s.Value).Build();
        var post = new Post();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(post);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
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
            await using var kill = new NpgsqlCommand("""
                select pg_terminate_backend(pid, 3000)
                from pg_stat_activity where datname = current_database()
                  and state = 'idle' and query like 'select pg_advisory_unlock(%orcacore-step:%'
                """, observer);
            Assert.True((bool?)await kill.ExecuteScalarAsync(ct));
            var key = StartIdempotencyKey.Create("two");
            var second = (await handle.StartOrGetAsync(2, key, ct)).GetHandleOrThrow();
            Assert.Equal(2, await second.WaitForOutputAsync(ct));
            Assert.Equal(second.InstanceId, (await handle.StartOrGetAsync(2, key, ct)).GetHandleOrThrow().InstanceId);
            Assert.Equal(2, post.Entries);
        }
        finally { await host.StopAsync(ct); }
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
