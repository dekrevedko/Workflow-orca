using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

var provider = args[0];
var starts = int.Parse(args[1]);
await using IDatabaseContainer? db = provider switch
{
    "InMemory" => null,
    "PostgreSql" => new PostgreSqlBuilder("postgres:17-alpine")
        .WithCommand("-c", "shared_preload_libraries=pg_stat_statements").Build(),
    "SqlServer" => new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build(),
    _ => throw new ArgumentException("Unknown provider.")
};
if (db != null) await db.StartAsync();
await using var pg = provider == "PostgreSql" ? new NpgsqlConnection(db!.GetConnectionString()) : null;
if (pg != null)
{
    await pg.OpenAsync();
    await using var enable = new NpgsqlCommand("create extension pg_stat_statements", pg);
    await enable.ExecuteNonQueryAsync();
}

for (var i = 2; i < args.Length; i++)
{
    var mode = args[i];
    if (mode is not ("disabled" or "grouped")) throw new ArgumentException("Unknown mode.");
    var disabled = mode == "disabled";
    var schema = $"trial{i:D4}";
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
    var token = timeout.Token;
    if (pg != null)
    {
        await using var setup = new NpgsqlCommand($"create schema {schema}; select pg_stat_statements_reset()", pg);
        await setup.ExecuteNonQueryAsync(token);
    }

    var defaults = new DurableEngineHostOptions();
    var options = new DurableEngineHostOptions
    {
        ContinuationExtraRecordLimit = disabled ? 0 : defaults.ContinuationExtraRecordLimit,
        ContinuationMaxRecordsPerInstance = disabled ? 1 : defaults.ContinuationMaxRecordsPerInstance,
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
        ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("test"), Pools = [] }
    };
    var step = new Sample();
    var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(x => x).Delay(TimeSpan.FromSeconds(1)).Then<Sample>().End(x => x.Value).Build();
    var builder = Host.CreateEmptyApplicationBuilder(null);
    var services = builder.Services;
    services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(step);
    if (pg != null) services.AddOrcaCorePostgreSqlDurableProvider(new(db!.GetConnectionString(), schema));
    else if (db != null) services.AddOrcaCoreSqlServerDurableProvider(new(db.GetConnectionString(), schema));
    else services.AddOrcaCoreInMemoryDurableProvider();
    var descriptor = services.Single(d => d.ServiceType == typeof(IWorkflowOutboxStore));
    services.Remove(descriptor);
    services.AddSingleton<IWorkflowOutboxStore>(sp => new ContinuationMeter(
        (IWorkflowOutboxStore)descriptor.ImplementationFactory!(sp), options));
    services.AddOrcaCoreDurableEngine(options).AddWorkflow(flow);
    using var host = builder.Build();
    var meter = (ContinuationMeter)host.Services.GetRequiredService<IWorkflowOutboxStore>();
    using var process = Process.GetCurrentProcess();
    VisitCounter.Visits = VisitCounter.Completed = 0;
    var cpu = process.TotalProcessorTime;
    var allocated = GC.GetTotalAllocatedBytes();
    await host.StartAsync(token);
    var workflow = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
    var events = host.Services.GetRequiredService<IWorkflowEventStore>();
    var elapsed = Stopwatch.StartNew();
    var inputs = Enumerable.Range(0, starts).ToArray();
    var submissions = Task.WhenAll(inputs.Select(async input =>
        (await workflow.StartOrGetAsync(input, StartIdempotencyKey.Create($"num{input}"), token)).GetHandleOrThrow()));
    try { await submissions.WaitAsync(token); }
    finally { meter.Open(); }
    var handles = await submissions;
    var outputs = await Task.WhenAll(handles.Select(async h => await h.WaitForOutputAsync(token)));
    elapsed.Stop();
    var drain = Stopwatch.StartNew();
    await meter.WaitForDrainAsync(token);
    drain.Stop();
    await host.StopAsync(token);
    var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
    var allocatedBytes = GC.GetTotalAllocatedBytes() - allocated;
    var sqlCalls = await CountSqlAsync(schema, token);

    var ids = handles.Select(h => h.InstanceId.Value).ToArray();
    if (!outputs.SequenceEqual(inputs) || ids.Distinct().Count() != starts ||
        step.Calls != starts || step.Entries.Count != starts || VisitCounter.Visits == 0)
        throw new InvalidDataException("Incorrect outputs, instances, step invocations or pump visits.");
    var claims = await meter.VerifyAsync(ids, token);
    var entry = new List<double>();
    foreach (var input in inputs)
    {
        var history = await events.LoadTailAsync(new WorkflowStreamId(handles[input].InstanceId), StreamVersion.Empty, token);
        _ = history.OfType<WorkflowTerminalEvent>().Single();
        var timer = history.OfType<WorkflowTimerScheduledEvent>().Single();
        entry.Add((step.Entries[input] - timer.FireAt).TotalMilliseconds);
    }
    Console.WriteLine("PERF " + JsonSerializer.Serialize(new
    {
        provider, mode, starts, calls = step.Calls, claims, cpuMs, allocatedBytes, sqlCalls,
        workers = options.ContinuationWorkerConcurrency, readLimit = options.ContinuationMaxRecordsPerClaim,
        extraLimit = options.ContinuationExtraRecordLimit, perInstance = options.ContinuationMaxRecordsPerInstance,
        visits = VisitCounter.Visits, completedRevisits = VisitCounter.Completed,
        elapsedMs = elapsed.Elapsed.TotalMilliseconds, drainMs = drain.Elapsed.TotalMilliseconds, entryMs = entry
    }));
}

async Task<long?> CountSqlAsync(string schema, CancellationToken token)
{
    if (pg != null)
    {
        await using var count = new NpgsqlCommand("""
            select sum(calls)::bigint from pg_stat_statements
            where dbid=(select oid from pg_database where datname=current_database())
              and query not like 'select pg_stat_statements_reset%'
            """, pg);
        return (long)(await count.ExecuteScalarAsync(token))!;
    }
    if (db == null) return null;
    await using var connection = new SqlConnection(db.GetConnectionString());
    await connection.OpenAsync(token);
    await using var query = new SqlCommand("""
        select sum(q.execution_count) from sys.dm_exec_query_stats q
        cross apply sys.dm_exec_sql_text(q.sql_handle) t
        where substring(t.text,q.statement_start_offset/2+1,
          ((case q.statement_end_offset when -1 then datalength(t.text) else q.statement_end_offset end)
          -q.statement_start_offset)/2+1) like @mask
        """, connection);
    query.Parameters.AddWithValue("@mask", $"%{schema}%");
    return (long)(await query.ExecuteScalarAsync(token))!;
}

sealed class Sample : IStep<int>
{
    internal int Calls;
    internal ConcurrentDictionary<int, DateTimeOffset> Entries { get; } = new();

    public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        Entries.TryAdd(context.State, DateTimeOffset.UtcNow);
        await Task.Delay(80, token);
        return new StepResult.Completed();
    }
}

sealed class Lifecycle : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
        Task.FromResult(DispatchResult.Success);
}
