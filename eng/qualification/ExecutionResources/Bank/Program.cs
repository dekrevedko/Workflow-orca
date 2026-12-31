using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(6));
var ct = budget.Token;
const string childConnection = "ORCA_BANK_SAMPLE_CHILD";
if (args is ["--worker"] && Environment.GetEnvironmentVariable(childConnection) is { } connection)
{
    await using var external = NpgsqlDataSource.Create(connection);
    using var victim = Worker(connection, external, new Audit(), victim: true);
    await victim.StartAsync(ct);
    await Post(victim, 1, ct);
    throw new InvalidOperationException("The replacement barrier was bypassed.");
}
if (args is not ([] or ["--replace"])) throw new ArgumentException("Use --replace to kill a posting worker.");
bool replace = args.Length != 0;
await using var server = new PostgreSqlBuilder("postgres:17-alpine").Build();
await server.StartAsync(ct);
await using var db = NpgsqlDataSource.Create(server.GetConnectionString());
await using (var setup = db.CreateCommand("""
    create table accounts(id int primary key, balance int not null);
    insert into accounts select i,0 from generate_series(1,8) i;
    create table receipts(id int primary key, amount int not null);
    """))
    await setup.ExecuteNonQueryAsync(ct);

var audit = new Audit();
var hosts = new List<IHost>();
async Task Add()
{
    var host = Worker(server.GetConnectionString(), db, audit);
    hosts.Add(host);
    await host.StartAsync(ct);
}
try
{
    await Add();
    await Add();
    if (replace)
    {
        // Only the child receives this throwaway container's connection string.
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        };
        info.ArgumentList.Add(typeof(Audit).Assembly.Location);
        info.ArgumentList.Add("--worker");
        info.Environment[childConnection] = server.GetConnectionString();
        using var victim = Process.Start(info) ?? throw new InvalidOperationException("Could not start the third worker.");
        try
        {
            if (await victim.StandardOutput.ReadLineAsync(ct) != "inside transfer 1")
                throw new InvalidOperationException("Missing transaction barrier.");
            if (await InFlight(db, ct) != 1) throw new InvalidOperationException("Expected a live transaction.");
        }
        finally
        {
            if (!victim.HasExited) victim.Kill();
            await victim.WaitForExitAsync(CancellationToken.None);
        }
        while (await InFlight(db, ct) != 0) await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        await using var count = db.CreateCommand("select count(*) from receipts where id=1");
        if ((long)(await count.ExecuteScalarAsync(ct))! != 0)
            throw new InvalidOperationException("The victim's transaction escaped rollback.");
        Console.WriteLine("Worker stopped inside the transaction. Its lock and uncommitted receipt are gone.");
    }
    await Add();
    // The same idempotency key reopens the first transfer on the replacement.
    var first = Enumerable.Range(1, 8).Select(id => Post(hosts[(id + 1) % 3], id, ct)).ToArray();
    await audit.Full.Task.WaitAsync(ct);
    var free = hosts[0].Services.GetRequiredService<IWorkflowDefinitionRegistry>()
        .GetRequiredHandle(Definitions.Free.Reference);
    var ninth = await free.StartOrGetAsync(9, StartIdempotencyKey.Create("independent"), ct);
    if (await ninth.GetHandleOrThrow().WaitForOutputAsync(ct) != 9 || await InFlight(db, ct) != 4)
        throw new InvalidOperationException("Unrelated work did not progress with four held transactions.");
    audit.Release.TrySetResult();
    await Task.WhenAll(first);
    foreach (var wave in Enumerable.Range(9, 56).Chunk(12))
        await Task.WhenAll(wave.Select(id => Post(hosts[id % 3], id, ct)));

    await using var totals = db.CreateCommand("""
        select (select count(*) from receipts),
               (select count(*) from receipts where id between 1 and 64 and amount=id*3),
               (select sum(balance) from accounts),
               (select count(*) from accounts a where balance =
                   (select sum(case when id%8+1=a.id then amount else 0 end
                             - case when (id-1)%8+1=a.id then amount else 0 end) from receipts))
        """);
    await using var result = await totals.ExecuteReaderAsync(ct);
    await result.ReadAsync(ct);
    if (result.GetInt64(0) != 64 || result.GetInt64(1) != 64 || result.GetInt64(2) != 0 ||
        result.GetInt64(3) != 8 || audit.Rollbacks != 8 || audit.Peak != 4 ||
        audit.Active != 0 || await InFlight(db, ct) != 0)
        throw new InvalidOperationException("The ledger, retries or physical transactions failed to reconcile.");
    Console.WriteLine($"64 receipts, eight balanced accounts, {audit.Rollbacks} deliberate rollbacks, peak {audit.Peak}, active 0, replacement {replace}.");
}
finally
{
    audit.Release.TrySetResult();
    foreach (var worker in hosts)
    {
        try { await worker.StopAsync(CancellationToken.None); }
        finally { worker.Dispose(); }
    }
}

static IHost Worker(string connectionString, NpgsqlDataSource data, Audit audit, bool victim = false)
{
    var builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddKeyedSingleton("ledger", data).AddSingleton(audit).AddTransient<Independent>();
    builder.Services.AddTransient(sp => new Transfer(sp.GetRequiredKeyedService<NpgsqlDataSource>("ledger"), audit, victim));
    builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(connectionString, "public"));
    builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
        ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("bank"), Pools = [] },
        ExecutionResources = ExecutionResourceCatalog.Create(c => c.For(Definitions.Ledger).Distributed().MaxConcurrent(4))
    }).AddWorkflow(Definitions.Book).AddWorkflow(Definitions.Free);
    return builder.Build();
}

static async Task Post(IHost host, int id, CancellationToken token)
{
    var workflow = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(Definitions.Book.Reference);
    var started = await workflow.StartOrGetAsync(id, StartIdempotencyKey.Create($"transfer-{id}"), token);
    if (await started.GetHandleOrThrow().WaitForOutputAsync(token) != id)
        throw new InvalidOperationException($"Transfer {id} did not settle.");
}

static async Task<long> InFlight(NpgsqlDataSource data, CancellationToken token)
{
    await using var check = data.CreateCommand(
        "select count(*) from pg_locks where locktype='advisory' and classid=9421 and objsubid=2 and granted");
    return (long)(await check.ExecuteScalarAsync(token))!;
}

static class Definitions
{
    public static readonly ExecutionResourceName Ledger = ExecutionResourceName.Create("ledger");
    public static readonly DurableWorkflowDefinition<int, int> Book =
        Workflow.Durable<int>(DefinitionId.Parse("c92c25a4-d25d-4131-91eb-130ec03bb42a"), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<Transfer>().UsingResource(Ledger).WithRetry(3, TimeSpan.FromMilliseconds(40))
            .End(s => s.Value).Build();
    public static readonly DurableWorkflowDefinition<int, int> Free =
        Workflow.Durable<int>(DefinitionId.Parse("d591fbbb-2844-41dc-88ad-b5142885d658"), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<Independent>().End(s => s.Value).Build();
}

sealed class Independent : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) =>
        ValueTask.FromResult<StepResult>(new StepResult.Completed());
}

sealed class Audit
{
    public int Active, Peak, Rollbacks, Arrived;
    public readonly TaskCompletionSource Full = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

sealed class Transfer(NpgsqlDataSource db, Audit audit, bool victim) : IStep<int>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
    {
        var id = context.State;
        var active = Interlocked.Increment(ref audit.Active);
        try
        {
            lock (audit) audit.Peak = Math.Max(active, audit.Peak);
            await using var conn = await db.OpenConnectionAsync(token);
            await using var tx = await conn.BeginTransactionAsync(token);
            // Each transfer has its own observation marker. It imposes no shared limit.
            await using var marker = new NpgsqlCommand("select pg_advisory_xact_lock(9421,$1)", conn, tx);
            marker.Parameters.AddWithValue(id);
            await marker.ExecuteNonQueryAsync(token);
            await using var receipt = new NpgsqlCommand(
                "insert into receipts values ($1,$1*3) on conflict (id) do nothing", conn, tx);
            receipt.Parameters.AddWithValue(id);
            var inserted = await receipt.ExecuteNonQueryAsync(token);
            if (victim)
            {
                Console.WriteLine("inside transfer 1");
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            if (Interlocked.Increment(ref audit.Arrived) == 4) audit.Full.TrySetResult();
            await audit.Release.Task.WaitAsync(token);
            if (inserted == 1)
            {
                // Acquire both rows in ascending order across all transfers.
                await using var update = new NpgsqlCommand("""
                    with locked as materialized
                        (select id from accounts where id in ($1,$2) order by id for update)
                    update accounts a set balance=balance+case when a.id=$1 then -$3 else $3 end
                    from locked where locked.id=a.id
                    """, conn, tx);
                update.Parameters.AddWithValue((id - 1) % 8 + 1);
                update.Parameters.AddWithValue(id % 8 + 1);
                update.Parameters.AddWithValue(id * 3);
                if (await update.ExecuteNonQueryAsync(token) != 2) throw new InvalidOperationException("Missing account.");
                if (id % 8 == 0 && context.Execution.AttemptNumber == 1)
                {
                    await tx.RollbackAsync(token);
                    Interlocked.Increment(ref audit.Rollbacks);
                    throw new IOException("Deliberately rolled back a posting.");
                }
            }
            await tx.CommitAsync(token);
            return new StepResult.Completed();
        }
        finally { Interlocked.Decrement(ref audit.Active); }
    }
}
