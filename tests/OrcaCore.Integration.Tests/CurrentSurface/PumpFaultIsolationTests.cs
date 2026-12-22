using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class PumpFaultIsolationTests
{
    [Fact]
    public Task Issue122_OnlyTheFailedTimerNeedsAnotherClaim() => RunBatchAsync(timer: true);

    [Fact]
    [Trait("AC", "DR-AC-004")]
    public Task Issue123_FailedContinuationMarkDoesNotCancelOrSkipOtherCharges() => RunBatchAsync(timer: false);

    private static async Task RunBatchAsync(bool timer)
    {
        const int count = 12;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(65));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var connection = db.GetConnectionString();
        var paid = WorkflowEventContract<int>.Create(EventName.Create("payment"), EventContractVersion.Initial);
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n);
        var flow = (timer ? start.Delay(TimeSpan.FromSeconds(2)).Then<Charge>()
            : start.Wait(paid, s => Invoice(s.Value)).Then<Charge>()).WithRetry(1).End(s => s.Value).Build();
        var charge = new Charge(timer);
        IHost Worker()
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddSingleton(charge).AddSingleton<IMessageDispatcher, Lifecycle>();
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
            builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
            return builder.Build();
        }

        var ids = new List<InstanceId>();
        using (var seed = Worker())
        {
            await seed.StartAsync(ct);
            foreach (var pump in seed.Services.GetServices<IHostedService>().OfType<BackgroundService>())
                await pump.StopAsync(ct);
            var handle = seed.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
            for (var n = 0; n < count; n++)
                ids.Add((await handle.StartOrGetAsync(n, StartIdempotencyKey.Create($"invoice-{n}"), ct)).GetHandleOrThrow().InstanceId);
            await seed.StopAsync(ct);
        }

        if (timer)
        {
            await Task.Delay(TimeSpan.FromSeconds(2.1), TimeProvider.System, ct);
        }
        else
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
            builder.Services.AddOrcaCoreEventReader(paid);
            builder.Services.AddOrcaCoreDurableEventIngress();
            using var callbacks = builder.Build();
            await callbacks.StartAsync(ct);
            var ingress = callbacks.Services.GetRequiredService<IWorkflowEventIngress>();
            for (var n = 0; n < count; n++)
            {
                var message = WorkflowInboundEvent<int>.Create(paid, EventId.Create($"payment-{n}"), Invoice(n),
                    null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(ids[n]), n);
                Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(message, ct));
                Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(message, ct));
            }
            await callbacks.StopAsync(ct);
        }

        await using var sql = new NpgsqlConnection(connection);
        await sql.OpenAsync(ct);
        await using var inject = new NpgsqlCommand(timer ? FailTimer : FailMark, sql);
        await inject.ExecuteNonQueryAsync(ct);
        // Stopping every seed pump leaves initial continue records. Their owners can
        // legitimately force a timer retry independently of the injected fault.
        // Keep the due batch locked until the normal continuation pump drains them.
        await using var gate = timer ? await sql.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct) : null;
        if (gate is not null)
        {
            await using var hold = new NpgsqlCommand(
                "select count(*) from (select timer_id from orcacore_timers for update) t", sql, gate);
            Assert.Equal(count, Convert.ToInt32(await hold.ExecuteScalarAsync(ct)));
        }

        using var worker = Worker();
        await worker.StartAsync(ct);
        try
        {
            var handle = worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(25));
            if (gate is not null)
            {
                await using var pending = new NpgsqlCommand("""
                    select exists(select 1 from orcacore_outbox where kind = 'continue' and state <> 'Dispatched')
                    """, sql, gate);
                while (await pending.ExecuteScalarAsync(budget.Token) is true)
                    await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, budget.Token);
                await gate.CommitAsync(budget.Token);
            }
            for (var n = 0; n < count; n++)
            {
                var instance = await handle.GetInstanceAsync(ids[n], budget.Token);
                Assert.Equal(n, await instance.WaitForOutputAsync(budget.Token));
            }
            await using var attempted = new NpgsqlCommand("select is_called from fail_once", sql);
            Assert.True((bool?)await attempted.ExecuteScalarAsync(ct));
            Assert.Equal(0, charge.Interrupted);
            Assert.Equal(Enumerable.Range(0, count), charge.Entries.Order());
            if (timer)
            {
                await using var claims = new NpgsqlCommand("select last_value from timer_claims", sql);
                Assert.Equal(count + 1, Convert.ToInt32(await claims.ExecuteScalarAsync(ct)));
            }
            else
            {
                // The first instance completed before its acknowledgement failed.
                // Successful output alone would not prove that its claim recovered.
                await using var drained = new NpgsqlCommand("""
                    select bool_and(state = 'Dispatched') and bool_or(dispatch_attempt > 1)
                    from orcacore_outbox where kind = 'continue'
                    """, sql);
                while (await drained.ExecuteScalarAsync(budget.Token) is not true)
                    await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, budget.Token);

                var store = worker.Services.GetRequiredService<IWorkflowEventStore>();
                foreach (var id in ids)
                {
                    var facts = await store.LoadTailAsync(new(id), StreamVersion.Empty, ct);
                    Assert.Single(facts.OfType<WorkflowWaitMatchedEvent>());
                    Assert.Single(facts.OfType<WorkflowStepCompletedEvent>());
                    Assert.Single(facts.OfType<WorkflowCompletedEvent>());
                }
            }
        }
        finally
        {
            charge.Release();
            await worker.StopAsync(ct);
        }
    }

    private const string FailTimer = """
        create sequence timer_claims;
        create sequence fail_once;
        create function note_claim() returns trigger language plpgsql as $$
        begin
            perform nextval('timer_claims');
            return new;
        end $$;
        create trigger note_claim after update on orcacore_timers for each row
            when (new.claimed) execute function note_claim();
        create function fail_first() returns trigger language plpgsql as $$
        begin
            if nextval('fail_once') = 1 then
                raise exception 'injected timer conflict' using errcode = '40P01';
            end if;
            return new;
        end $$;
        create trigger fail_first before insert on orcacore_events for each row
            when (new.event_type = 'WorkflowTimerFiredEvent') execute function fail_first();
        """;

    private const string FailMark = """
        create sequence fail_once;
        create function fail_first() returns trigger language plpgsql as $$
        begin
            if exists (select 1 from orcacore_events e where e.stream_id = new.instance_id
                       and e.event_type = 'WorkflowCompletedEvent') and nextval('fail_once') = 1 then
                raise exception 'injected mark conflict' using errcode = '40001';
            end if;
            return new;
        end $$;
        create trigger fail_first before update on orcacore_outbox for each row
            when (new.kind = 'continue' and new.state = 'Dispatched') execute function fail_first();
        """;

    private static CorrelationId Invoice(int n) => CorrelationId.Create($"invoice-{n}");

    private sealed class Charge(bool timer) : IStep<int>
    {
        private readonly TaskCompletionSource full = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int entered;
        public int Interrupted;
        public ConcurrentQueue<int> Entries { get; } = new();
        public void Release() { full.TrySetResult(); next.TrySetResult(); }

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Entries.Enqueue(context.State);
            if (!timer)
            {
                // Fill the default eight workers. Only the first returns, so
                // its failed mark must not interrupt the other seven bodies.
                var ordinal = Interlocked.Increment(ref entered);
                if (ordinal == 8) full.TrySetResult();
                if (ordinal == 9) next.TrySetResult();
                try
                {
                    await (ordinal == 1 ? full : next).Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref Interrupted);
                    throw new IOException("charge interrupted");
                }
            }
            return new StepResult.Completed();
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
