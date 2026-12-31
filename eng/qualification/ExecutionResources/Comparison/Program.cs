using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

if (args.Length != 6 || args[0] is not ("pg" or "sql") ||
    args[1] is not ("unbound" or "local" or "distributed") || args[2] is not ("1" or "3") ||
    (args[2] == "3" && args[1] != "distributed"))
    throw new ArgumentException("Usage: Comparison pg|sql unbound|local|distributed 1|3 count seed output");

bool pg = args[0] == "pg";
string profile = args[1];
int hostCount = int.Parse(args[2]), count = int.Parse(args[3]), seed = int.Parse(args[4]);
string output = args[5];
if (count < 8 || Directory.Exists(output)) throw new ArgumentException("Need at least 8 jobs and a fresh directory.");
Directory.CreateDirectory(output);
#if CANDIDATE
const string arm = "candidate";
#else
const string arm = "control";
#endif
int concurrency = profile == "unbound" ? 8 : 4;
using var timeout = new CancellationTokenSource(TimeSpan.FromHours(8));
CancellationToken token = timeout.Token;
await using var postgres = pg ? new PostgreSqlBuilder("postgres:17-alpine")
    .WithCommand("-c", "shared_preload_libraries=pg_stat_statements").Build() : null;
await using var sql = pg ? null : new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
if (pg) await postgres!.StartAsync(token);
else await sql!.StartAsync(token);
var connection = pg ? postgres!.GetConnectionString() : sql!.GetConnectionString();
DbConnection Open() => pg ? new NpgsqlConnection(connection) : new SqlConnection(connection);
await using var db = Open();
await db.OpenAsync(token);

async Task<string> Scalar(string text)
{
    await using var command = db.CreateCommand();
    command.CommandText = text;
    return Convert.ToString(await command.ExecuteScalarAsync(token))!;
}

if (pg) await Scalar("create extension pg_stat_statements");
await Scalar("create table receipts(id int primary key, amount int not null)");
string version = await Scalar(pg ? "select version()" : "select @@version");
var hosts = new List<IHost>();
var counters = new Receipts(Open);
var builder = Workflow.Durable<int>(DefinitionId.Parse("a477ae74-d6dc-42a6-a501-49085d86a123"), DefinitionVersion.Initial)
    .Init<int>(n => n).Then<Save>();
#if CANDIDATE
var key = ExecutionResourceName.Create("orders");
if (profile != "unbound") builder.UsingResource(key);
#endif
var definition = builder.End(s => s.Value).Build();
var job = new AsyncLocal<Sample?>();
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == "OrcaCore.Engine.Durable",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
    ActivityStopped = activity =>
    {
        if (job.Value is { } current && activity.GetTagItem("orca.command.type") is "StartWorkflowCommand"
            && activity.GetTagItem("outcome") is "Committed")
        {
            Interlocked.Increment(ref current.Acceptances);
            Interlocked.CompareExchange(ref current.Accepted, Stopwatch.GetTimestamp(), 0);
        }
    }
};
ActivitySource.AddActivityListener(listener);

try
{
    for (int i = 0; i < hostCount; i++)
    {
        var b = Host.CreateApplicationBuilder();
        b.Logging.ClearProviders();
        b.Services.AddSingleton(counters).AddTransient<Save>();
        if (pg) b.Services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
        else b.Services.AddOrcaCoreSqlServerDurableProvider(new(connection, "bench"));
        b.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            ContinuationWorkerConcurrency = 8,
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("comparison"), Pools = [] },
#if CANDIDATE
            ExecutionResources = ExecutionResourceCatalog.Create(c =>
            {
                if (profile == "local") c.For(key).OnThisHost().MaxConcurrent(4);
                if (profile == "distributed") c.For(key).Distributed().MaxConcurrent(4);
            })
#endif
        }).AddWorkflow(definition);
        var host = b.Build();
        hosts.Add(host);
        await host.StartAsync(token);
    }
    var handles = hosts.Select(host => host.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
        .GetRequiredHandle(definition.Reference)).ToArray();
    int[] ids = Enumerable.Range(1, count).ToArray();
    new Random(seed).Shuffle(ids);
    var samples = new Sample[count];
    if (pg) await Scalar("select pg_stat_statements_reset()");
    else await StartCounters();
    long begin = Stopwatch.GetTimestamp();
    await Parallel.ForEachAsync(ids, new ParallelOptions
    {
        MaxDegreeOfParallelism = concurrency,
        CancellationToken = token
    }, async (id, ct) =>
    {
        var sample = job.Value = samples[id - 1] = new Sample { Id = id };
        sample.Submitted = Stopwatch.GetTimestamp();
        var handle = (await handles[(id - 1) % hostCount]
            .StartOrGetAsync(id, StartIdempotencyKey.Create($"save-{id}"), ct)).GetHandleOrThrow();
        if (await handle.WaitForOutputAsync(ct) != id) throw new InvalidOperationException("Incorrect workflow output.");
        sample.End = Stopwatch.GetTimestamp();
        job.Value = null;
        if (sample.Acceptances != 1 || sample.Accepted < sample.Submitted || sample.End < sample.Accepted)
            throw new InvalidOperationException($"Missing or duplicate committed start for {id}, observed {sample.Acceptances}.");
    });
    double elapsed = Stopwatch.GetElapsedTime(begin).TotalSeconds;
    var statements = await StatementCounts();
    var ordered = samples.Select(s => s.LatencyMs).Order().ToArray();
    double Quantile(double p) => ordered[(int)Math.Ceiling(count * p) - 1];
    string rows = await Scalar($"select count(*) from receipts where id between 1 and {count} and amount=id*3");
    if (int.Parse(rows) != count || counters.Starts != count || counters.Active != 0 || counters.Peak > concurrency)
        throw new InvalidOperationException("Invalid ledger, retry or concurrency.");
    var result = new
    {
        arm, provider = args[0], profile, hostCount, count, seed, version, concurrency,
        workersPerHost = 8, processors = Environment.ProcessorCount,
        os = Environment.OSVersion.ToString(), runtime = Environment.Version.ToString(),
        driverClockHz = Stopwatch.Frequency, starts = counters.Starts, peak = counters.Peak, seconds = elapsed,
        jobsPerSecond = count / elapsed, p50 = Quantile(.50), p95 = Quantile(.95), p99 = Quantile(.99),
        statements
    };
    File.WriteAllText(Path.Combine(output, "timings.json"), JsonSerializer.Serialize(samples,
        new JsonSerializerOptions { IncludeFields = true }));
    string summary = JsonSerializer.Serialize(result);
    File.WriteAllText(Path.Combine(output, "result.json"), summary);
    Console.WriteLine(summary);
}
finally
{
    foreach (var host in hosts)
    {
        try { await host.StopAsync(CancellationToken.None); }
        finally { host.Dispose(); }
    }
}

async Task StartCounters()
{
    foreach (string name in new[] { "all", "ordinary", "business" })
    {
        string filter = name switch
        {
            "business" => " and [sqlserver].[like_i_sql_unicode_string]([statement],N'%insert into receipts%')",
            "ordinary" => " and [sqlserver].[like_i_sql_unicode_string]([statement],N'%orcacore_ordinary_%')",
            _ => ""
        };
        await Scalar($"""
            create event session [bench_{name}] on server
            add event sqlserver.sql_statement_completed(where ([sqlserver].[is_system]=(0){filter})),
            add event sqlserver.sp_statement_completed(where ([sqlserver].[is_system]=(0){filter}))
            add target package0.event_counter with (max_dispatch_latency=1 seconds)
            """);
        await Scalar($"alter event session [bench_{name}] on server state=start");
    }
}

async Task<Dictionary<string,long>> StatementCounts()
{
    var values = new Dictionary<string,long>();
    if (pg)
    {
        if (await Scalar("select dealloc from pg_stat_statements_info") != "0")
            throw new InvalidOperationException("PostgreSQL evicted statement counters.");
        string raw = await Scalar("""
            select json_agg(json_build_object('sql',query,'calls',calls,'ms',total_exec_time,
                                              'rows',rows,'walBytes',wal_bytes))::text
            from pg_stat_statements where dbid=(select oid from pg_database where datname=current_database())
            """);
        File.WriteAllText(Path.Combine(output, "statements.json"), raw);
        using var data = JsonDocument.Parse(raw);
        foreach (string category in new[] { "all", "ordinary", "business" })
        {
            string pattern = category switch { "business" => "insert into receipts", "ordinary" => "orcacore_ordinary_", _ => "" };
            values[category] = data.RootElement.EnumerateArray()
                .Where(s => s.GetProperty("sql").GetString()!.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                .Sum(s => s.GetProperty("calls").GetInt64());
        }
    }
    else
    {
        // Read the in-memory counters before the sessions are destroyed.
        foreach (string category in new[] { "all", "ordinary", "business" })
        {
            string xml = await Scalar($"""
                select cast(t.target_data as nvarchar(max)) from sys.dm_xe_session_targets t
                join sys.dm_xe_sessions s on s.address=t.event_session_address where s.name='bench_{category}'
                    and s.dropped_event_count=0 and s.dropped_buffer_count=0
                """);
            File.WriteAllText(Path.Combine(output, category + ".xml"), xml);
            var events = System.Xml.Linq.XDocument.Parse(xml);
            if ((string?)events.Root?.Attribute("truncated") != "0")
                throw new InvalidOperationException("SQL Server truncated the event counter.");
            values[category] = events.Descendants("Event")
                .Sum(e => (long)e.Attribute("count")!);
        }
    }
    bool valid = values["all"] >= values["business"] && values["business"] == count;
#if CANDIDATE
    if (profile == "distributed") valid &= values["ordinary"] >= count;
#endif
    if (!valid)
        throw new InvalidOperationException($"Invalid statement counters {JsonSerializer.Serialize(values)}.");
    return values;
}

sealed class Sample
{
    public int Id;
    public int Acceptances;
    public long Submitted, Accepted, End;
    public double LatencyMs => Stopwatch.GetElapsedTime(Accepted, End).TotalMilliseconds;
}

sealed class Receipts(Func<DbConnection> open)
{
    public int Active, Peak, Starts;
    public async Task WriteAsync(int id, CancellationToken token)
    {
        Interlocked.Increment(ref Starts);
        int active = Interlocked.Increment(ref Active);
        for (int peak = Volatile.Read(ref Peak); active > peak; peak = Volatile.Read(ref Peak))
            if (Interlocked.CompareExchange(ref Peak, active, peak) == peak) break;
        try
        {
            await using var connection = open();
            await connection.OpenAsync(token);
            await using var command = connection.CreateCommand();
            command.CommandText = "insert into receipts(id, amount) values(@id, @amount)";
            foreach (var (name, value) in new[] { ("id", id), ("amount", 3 * id) })
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            if (await command.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Missing receipt.");
        }
        finally { Interlocked.Decrement(ref Active); }
    }
}

sealed class Save(Receipts receipts) : IStep<int>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
    {
        await receipts.WriteAsync(context.State, token);
        return new StepResult.Completed();
    }
}
