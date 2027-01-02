using System.Collections.Concurrent;
using System.Diagnostics;
using OrcaCore.Abstractions.Providers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore.Durable.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore;
using OrcaCore.Hosting;
using Testcontainers.PostgreSql;

const string usage = "Usage: Orders [count >= 16] [split|whole] [1|2] [--retry] [--durable]";
bool durable = args.Contains("--durable");
args = args.Where(a => a != "--durable").ToArray();
int count = args.Length > 0 ? int.Parse(args[0]) : 10_000;
string mode = args.Length > 1 ? args[1] : "split";
int hosts = args.Length > 2 ? int.Parse(args[2]) : 1;
bool retry = args.Length == 4 && args[3] == "--retry";
if (count < 16 || mode is not ("split" or "whole") || hosts is not (1 or 2)
    || args.Length > 4 || (args.Length == 4 && !retry)) throw new ArgumentException(usage);

using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(durable ? Math.Max(5, count / 10) : 10));
var token = budget.Token;
await using var server = new PostgreSqlBuilder("postgres:17-alpine").Build();
await server.StartAsync(token);
await using var control = NpgsqlDataSource.Create(server.GetConnectionString());
await using (var create = control.CreateCommand(
    "create table posted(id int primary key, kind text not null, amount int not null)"))
    await create.ExecuteNonQueryAsync(token);

var all = new Counters(4 * hosts);
var ledgers = Enumerable.Range(0, hosts).Select(_ => new Ledger(server.GetConnectionString(), mode, retry, all)).ToArray();
var workers = new List<Worker>();
var lifecycle = new LifecycleAudit();
try
{
    foreach (var ledger in ledgers)
        workers.Add(durable ? await Worker.DurableAsync(ledger, server.GetConnectionString(), lifecycle, token)
            : Worker.Create(ledger));
    var sw = Stopwatch.StartNew();
    await Parallel.ForEachAsync(Enumerable.Range(1, count), new ParallelOptions
    {
        MaxDegreeOfParallelism = durable ? 24 : 256, CancellationToken = token
    }, async (id, ct) =>
    {
        // Alternate order and invoice, then alternate hosts after each pair.
        var worker = workers[((id - 1) / 2) % hosts];
        var handle = id % 2 == 1 ? worker.Orders : worker.Invoices;
        var job = (await handle(id, StartIdempotencyKey.Create($"post-{id}"), ct)).GetHandleOrThrow();
        if (await job.WaitForOutputAsync(ct) != id) throw new Exception($"Wrong output for {id}");
    });
    sw.Stop();
    // The primary key ensures uniqueness. Checking the range, count and payload proves completeness.
    await using var check = control.CreateCommand("""
        select count(*) from posted where id between 1 and $1 and amount = 3 * id
        and kind = case when id % 2 = 1 then 'order' else 'invoice' end
        """);
    check.Parameters.AddWithValue(count);
    var valid = (long)(await check.ExecuteScalarAsync(token))!;
    await using var total = control.CreateCommand("select count(*) from posted");
    if (valid != count || (long)(await total.ExecuteScalarAsync(token))! != count)
        throw new Exception("The ledger did not reconcile.");
    var calls = ledgers.Sum(l => l.Calls);
    var calculations = ledgers.Sum(l => l.Calculations);
    var notifications = ledgers.Sum(l => l.Notifications);
    if (calls != count + (retry ? 1 : 0) || calculations != (mode == "split" ? count : calls)
        || notifications != count || ledgers.Any(l => l.Bodies.Peak != 4 || l.Bodies.Active != 0)
        || all.Active != 0 || all.Peak != 4 * hosts)
        throw new Exception($"Unexpected counts {calls}/{calculations}/{notifications}, peak {all.Peak}");
    if (durable) await lifecycle.ReconcileAsync(control, count, token);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        count, mode, hosts, durable, retry, valid, calls, calculations, notifications,
        peak = all.Peak, perHost = ledgers.Select(l => l.Bodies.Peak), remaining = all.Active,
        elapsedMs = sw.ElapsedMilliseconds, lifecycleDeliveries = lifecycle.Count
    }));
}
finally
{
    foreach (var worker in workers) await worker.Shutdown();
    foreach (var ledger in ledgers) await ledger.Database.DisposeAsync();
}

delegate ValueTask<WorkflowStartResult<WorkflowInstanceHandle<int>>> Start(int id, StartIdempotencyKey key, CancellationToken token);

sealed record Worker(Func<ValueTask> Shutdown, Start Orders, Start Invoices)
{
    public static Worker Create(Ledger ledger)
    {
        var db = ExecutionResourceName.Create(Ledger.Key);
        var services = new ServiceCollection();
        services.AddKeyedSingleton(Ledger.Key, ledger);
        services.AddTransient<SaveOrder>().AddTransient<SaveInvoice>().AddTransient<Calculate>().AddTransient<Notify>();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            TransientPools = [],
            ExecutionResources = ExecutionResourceCatalog.Create(c => c.For(db).OnThisHost().MaxConcurrent(4))
        });
        var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
        EphemeralWorkflowBuilder<int, int> Begin()
        {
            var workflow = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n);
            if (ledger.Split) workflow.Then<Calculate>();
            return workflow;
        }
        var orders = Begin().Then<SaveOrder>().UsingResource(db).WithRetry(2, TimeSpan.FromMilliseconds(20));
        var invoices = Begin().Then<SaveInvoice>().WithRetry(2, TimeSpan.FromMilliseconds(20));
        if (ledger.Split) { orders.Then<Notify>(); invoices.Then<Notify>(); }
        return new Worker(provider.DisposeAsync,
            registry.Register(orders.End(state => state.Value).Build()).GetHandleOrThrow().StartOrGetAsync,
            registry.Register(invoices.End(state => state.Value).Build()).GetHandleOrThrow().StartOrGetAsync);
    }

    public static async Task<Worker> DurableAsync(Ledger ledger, string connection, LifecycleAudit lifecycle, CancellationToken token)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IMessageDispatcher>(lifecycle);
        builder.Services.AddKeyedSingleton(Ledger.Key, ledger);
        builder.Services.AddTransient<SaveOrder>().AddTransient<SaveInvoice>().AddTransient<Calculate>().AddTransient<Notify>();
        var db = ExecutionResourceName.Create(Ledger.Key);
        DurableWorkflowBuilder<int, int> Begin()
        {
            var workflow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n);
            if (ledger.Split) workflow.Then<Calculate>();
            return workflow;
        }
        var orders = Begin().Then<SaveOrder>().UsingResource(db).WithRetry(2, TimeSpan.FromMilliseconds(20));
        var invoices = Begin().Then<SaveInvoice>().WithRetry(2, TimeSpan.FromMilliseconds(20));
        if (ledger.Split) { orders.Then<Notify>(); invoices.Then<Notify>(); }
        // The hosts share one business database. Distinct definitions keep each submitted
        // job on its chosen worker for the per-host comparison.
        var order = orders.End(s => s.Value).Build();
        var invoice = invoices.End(s => s.Value).Build();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("orders"), Pools = [] },
            ExecutionResources = ExecutionResourceCatalog.Create(c => c.For(db).OnThisHost().MaxConcurrent(4))
        }).AddWorkflow(order).AddWorkflow(invoice);
        var host = builder.Build();
        async ValueTask Shutdown()
        {
            try { await host.StopAsync(CancellationToken.None); }
            finally { host.Dispose(); }
        }
        try
        {
            await host.StartAsync(token);
            var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
            return new Worker(Shutdown, registry.GetRequiredHandle(order.Reference).StartOrGetAsync,
                registry.GetRequiredHandle(invoice.Reference).StartOrGetAsync);
        }
        catch { host.Dispose(); throw; }
    }
}

// This sample consumes only lifecycle notifications. Record each delivery
// once even if the outbox retries it. A real sink needs durable deduplication.
sealed class LifecycleAudit : IMessageDispatcher
{
    private readonly ConcurrentDictionary<Guid, byte> delivered = new();
    public int Count => delivered.Count;

    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token)
    {
        if (record.Kind != "workflow-lifecycle-v1") throw new InvalidOperationException(record.Kind);
        delivered.TryAdd(record.OutboxRecordId.Value, 0);
        return Task.FromResult(DispatchResult.Success);
    }

    // A workflow can return its output before the final outbox acknowledgements.
    // This read-only check is specific to the disposable PostgreSQL fixture.
    public async Task ReconcileAsync(NpgsqlDataSource database, int count, CancellationToken token)
    {
        await using var pending = database.CreateCommand("""
            select (select count(*) from orcacore_outbox where state <> 'Dispatched'),
                   (select count(*) from orcacore_timers),
                   (select count(*) from orcacore_ordinary_waits),
                   (select count(*) from orcacore_instance_authority where recover_at is not null)
            """);
        while (true)
        {
            await using (var rows = await pending.ExecuteReaderAsync(token))
            {
                await rows.ReadAsync(token);
                var totals = Enumerable.Range(0, 4).Select(rows.GetInt64).ToArray();
                if (totals.All(n => n == 0)) break;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    outbox = totals[0], timers = totals[1], waits = totals[2], recoverable = totals[3]
                }));
            }
            await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
        await using var verify = database.CreateCommand("""
            select count(*) from orcacore_instance_authority
            where payload::jsonb->>'Terminal' = 'true' and payload::jsonb->>'OrdinaryWaits' is null
            """);
        if ((long)(await verify.ExecuteScalarAsync(token))! != count)
            throw new Exception("An order did not reach a terminal state or still owns a wait.");
        await using var notices = database.CreateCommand("""
            select outbox_record_id from orcacore_outbox where kind='workflow-lifecycle-v1'
            """);
        await using var reader = await notices.ExecuteReaderAsync(token);
        var seen = 0;
        while (await reader.ReadAsync(token))
        {
            if (!delivered.ContainsKey(reader.GetGuid(0))) throw new Exception("Missing lifecycle delivery.");
            seen++;
        }
        if (seen < count || seen != Count) throw new Exception($"Lifecycle count mismatch {seen}/{Count}.");
    }
}

sealed class SaveOrder([FromKeyedServices(Ledger.Key)] Ledger db) : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) =>
        db.PostAsync(context.State, "order", token);
}

[UsesResource(Ledger.Key)]
sealed class SaveInvoice([FromKeyedServices(Ledger.Key)] Ledger db) : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) =>
        db.PostAsync(context.State, "invoice", token);
}

sealed class Calculate([FromKeyedServices(Ledger.Key)] Ledger db) : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) => db.CalculateAsync(token);
}

sealed class Notify([FromKeyedServices(Ledger.Key)] Ledger db) : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) => db.NotifyAsync(token);
}

sealed class Ledger(string connection, string mode, bool retry, Counters all)
{
    public const string Key = "orders-db";
    public bool Split => mode == "split";
    // Headroom makes the Orca policy the limiting factor, even with 32 physical connections available.
    public NpgsqlDataSource Database { get; } = NpgsqlDataSource.Create(
        new NpgsqlConnectionStringBuilder(connection) { MaxPoolSize = 32 }.ConnectionString);
    public Counters Bodies { get; } = new();
    public int Calls, Calculations, Notifications;
    private int injected;

    public async ValueTask<StepResult> CalculateAsync(CancellationToken token)
    {
        Interlocked.Increment(ref Calculations);
        await Task.Delay(TimeSpan.FromMilliseconds(20), token);
        return new StepResult.Completed();
    }

    public async ValueTask<StepResult> NotifyAsync(CancellationToken token)
    {
        Interlocked.Increment(ref Notifications);
        await Task.Delay(TimeSpan.FromMilliseconds(5), token);
        return new StepResult.Completed();
    }

    public async ValueTask<StepResult> PostAsync(int id, string kind, CancellationToken token)
    {
        Bodies.Enter();
        all.Enter();
        Interlocked.Increment(ref Calls);
        try
        {
            // Hold the first group until both step types can fill every host.
            await all.Saturated.Task.WaitAsync(token);
            if (!Split) await CalculateAsync(token);
            await using (var command = Database.CreateCommand(
                "insert into posted values ($1, $2, $3) on conflict (id) do nothing"))
            {
                command.Parameters.AddWithValue(id);
                command.Parameters.AddWithValue(kind);
                command.Parameters.AddWithValue(3 * id);
                await command.ExecuteNonQueryAsync(token);
            }
            if (retry && id == 1 && Interlocked.Exchange(ref injected, 1) == 0)
                throw new IOException("Simulated reply loss after the business commit.");
            if (!Split) await NotifyAsync(token);
            return new StepResult.Completed();
        }
        finally { all.Exit(); Bodies.Exit(); }
    }
}

sealed class Counters(int target = 4)
{
    public TaskCompletionSource Saturated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Active, Peak;
    public void Enter()
    {
        var active = Interlocked.Increment(ref Active);
        if (active >= target) Saturated.TrySetResult();
        int peak;
        while (active > (peak = Volatile.Read(ref Peak)))
            if (Interlocked.CompareExchange(ref Peak, active, peak) == peak) break;
    }
    public void Exit() => Interlocked.Decrement(ref Active);
}
