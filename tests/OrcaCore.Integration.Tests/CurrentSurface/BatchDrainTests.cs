using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class BatchDrainTests
{
    [Fact]
    public Task Issue113_InterruptedNotificationBatchIsImmediatelyClaimable() => DrainAsync("workflow-event");

    [Fact]
    public Task Issue115_InterruptedRenewalBatchIsImmediatelyClaimable() => DrainAsync("timer");

    [Fact]
    public Task Issue116_InterruptedImportsReleaseUnenteredGroups() => DrainAsync("continue");

    private static async Task DrainAsync(string lane)
    {
        const int count = 12;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(100));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var connectionString = db.GetConnectionString();
        var paid = WorkflowEventContract<int>.Create(EventName.Create("payment"), EventContractVersion.Initial);
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n);
        var flow = (lane switch
        {
            "timer" => start.Delay(TimeSpan.FromSeconds(2)).Then<Handler>(),
            "continue" => start.Wait(paid, s => Invoice(s.Value)).Then<Handler>(),
            _ => start.Publish(paid, s => Invoice(s.Value), s => s.Value)
        }).End(s => s.Value).Build();

        IHost Worker(Handler handler)
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            // Exercise the default host deadline for continuations. Claim cleanup
            // must finish before the host disposes storage.
            if (lane != "continue")
                builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(50));
            builder.Services.AddSingleton(handler).AddSingleton<IWorkflowEventDispatcher>(handler)
                .AddSingleton<IMessageDispatcher, Lifecycle>();
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(connectionString, "public"));
            builder.Services.AddOrcaCoreEventWriter(paid);
            builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
            return builder.Build();
        }

        var ids = new List<InstanceId>();
        using (var seed = Worker(new Handler(false)))
        {
            await seed.StartAsync(ct);
            // Keep the initialized provider and foreground API, with no consumers during batch creation.
            foreach (var loop in seed.Services.GetServices<IHostedService>().OfType<BackgroundService>())
                await loop.StopAsync(ct);
            var handle = seed.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
            for (var n = 0; n < count; n++)
            {
                var instance = (await handle.StartOrGetAsync(n, StartIdempotencyKey.Create($"invoice-{n}"), ct)).GetHandleOrThrow();
                ids.Add(instance.InstanceId);
            }
            await seed.StopAsync(ct);
        }
        if (lane == "continue")
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(connectionString, "public"));
            builder.Services.AddOrcaCoreEventReader(paid);
            builder.Services.AddOrcaCoreDurableEventIngress();
            using var callbacks = builder.Build();
            await callbacks.StartAsync(ct);
            var ingress = callbacks.Services.GetRequiredService<IWorkflowEventIngress>();
            for (var n = 0; n < count; n++)
                Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(
                    WorkflowInboundEvent<int>.Create(paid, EventId.Create($"payment-{n}"), Invoice(n), null,
                        DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(ids[n]), n), ct));
            await callbacks.StopAsync(ct);
        }

        await using var sql = new NpgsqlConnection(connectionString);
        await sql.OpenAsync(ct);
        async Task<int> ClaimedAsync()
        {
            await using var cmd = new NpgsqlCommand(lane == "timer"
                ? "select count(*) from orcacore_timers where claimed"
                : "select count(*) from orcacore_outbox where kind = @kind and state = 'Claimed'", sql);
            cmd.Parameters.AddWithValue("kind", lane);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
        }

        var blocked = new Handler(true);
        using (var first = Worker(blocked))
        {
            if (lane == "timer")
            {
                await Task.Delay(TimeSpan.FromSeconds(2.1), TimeProvider.System, ct);
                await using var hold = new NpgsqlCommand("begin; lock table orcacore_events in share mode", sql);
                await hold.ExecuteNonQueryAsync(ct);
            }
            await first.StartAsync(ct);
            if (lane != "timer") await blocked.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(10));
            // Eight reserved workers own the only leased imports. Remaining
            // groups must stay available without waiting for host shutdown.
            var expected = lane == "continue" ? 8 : count;
            while (await ClaimedAsync() < expected)
                await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ready.Token);
            if (lane == "continue") Assert.Equal(expected, await ClaimedAsync());
            await first.StopAsync(ct);
            if (lane == "timer")
            {
                await using var release = new NpgsqlCommand("rollback", sql);
                await release.ExecuteNonQueryAsync(ct);
            }
            Assert.Equal(0, await ClaimedAsync());
        }

        var completed = new Handler(false);
        using var next = Worker(completed);
        await next.StartAsync(ct);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(18));
        var recovered = next.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        for (var n = 0; n < count; n++)
        {
            var instance = await recovered.GetInstanceAsync(ids[n], budget.Token);
            Assert.Equal(n, await instance.WaitForOutputAsync(budget.Token));
        }
        while (completed.Values.Count < count)
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, budget.Token);
        await next.StopAsync(ct);
        Assert.Equal(Enumerable.Range(0, count), completed.Values.Order());
    }

    private static CorrelationId Invoice(int n) => CorrelationId.Create($"invoice-{n}");

    private sealed class Handler(bool block) : IStep<int>, IWorkflowEventDispatcher
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<int> Values { get; } = new();

        private async Task RecordAsync(int value, CancellationToken token)
        {
            Entered.TrySetResult();
            if (block) await Task.Delay(Timeout.Infinite, token);
            Values.Enqueue(value);
        }

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            await RecordAsync(context.State, token);
            return new StepResult.Completed();
        }

        public async ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
        {
            await RecordAsync(int.Parse(message.CorrelationId.Value["invoice-".Length..]), token);
            return new WorkflowEventDispatchResult.Succeeded();
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
