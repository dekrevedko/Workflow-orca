using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

static void Check(bool assertion, string invariant)
{
    if (!assertion) throw new CheckFailure(invariant);
}
static void Print(string name, object record) => Console.WriteLine(name + " " + JsonSerializer.Serialize(record));
try
{
    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(args[0] == "worker" ? 150 : 600));
    var ct = budget.Token;
    if (args[0] == "worker")
    {
        await RunWorker(args[1], args[2], args[3], args[4], ct);
    }
    else
    {
        Check(args is ["series", "PostgreSql" or "SqlServer"], "series PostgreSql or series SqlServer");
        foreach (var provider in args.Skip(1))
            await RunSeries(provider, ct);
    }
    return 0;
}
catch (Exception ex)
{
    for (Exception? e = ex; e is not null; e = e.InnerException)
        Print("ERROR", new { Type = e.GetType().Name, Invariant = e is CheckFailure ? e.Message : "", Stack = e.StackTrace?.Split('\n').Take(4).ToArray() });
    return 1;
}

static async Task RunSeries(string provider, CancellationToken ct)
{
    var image = provider == "PostgreSql" ? "postgres:17-alpine" : "mcr.microsoft.com/mssql/server:2022-latest";
    await using IDatabaseContainer database = provider == "PostgreSql" ? new PostgreSqlBuilder(image).Build() : new MsSqlBuilder(image).Build();
    await database.StartAsync(ct);
    var connection = database.GetConnectionString();
    foreach (var (schema, source, workers) in new (string, string, string[])[]{
        ("rollback","candidate",["baseline"]),
        ("upgrade","baseline",["candidate"]),
        ("mixed","candidate",["baseline","candidate"])})
    {
        if (provider == "PostgreSql")
        {
            await using var conn = new NpgsqlConnection(connection);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("CREATE SCHEMA " + schema, conn);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var seed = await SpawnAsync(provider, schema, source, "seed", connection, ct);
        var exit = DateTimeOffset.UtcNow;
        Check(exit < seed.Due, "seed process exited before due");
        Check(seed.Entries.Length == 0 && seed.Fired is null && seed.Terminals == 0 && seed.CompletedPaths.Length == 0, "seed parked");
        if (workers.Length == 1) await Task.Delay(seed.Due.AddMilliseconds(900) - exit, ct);
        var resumed = await Task.WhenAll(workers.Select(flavor => SpawnAsync(provider, schema, flavor, seed.Instance.ToString(), connection, ct)));
        var entry = resumed.SelectMany(w => w.Entries).Single();
        Check(resumed.Select(x => x.Pid).Append(seed.Pid).Distinct().Count() == workers.Length + 1, "independent process IDs");
        Check(resumed.Select(x => x.EngineSha256).Append(seed.EngineSha256).Distinct().Count() == 2, "different binaries");
        Check(resumed.All(x => x.Instance == seed.Instance && x.Due == seed.Due && x.Timer == seed.Timer && x.Fingerprint == seed.Fingerprint), "same persisted coordinates");
        Check(resumed.All(x => x.Output == 73 && x.Fired >= seed.Due && x.Terminals == 1 && x.CompletedPaths.SequenceEqual(["owned-suspension-recovery", "root/2"]) && x.Status == "Completed"), "one completed terminal, step and output");
        Check(resumed.All(x => x.Fired == resumed.First().Fired && x.Terminal == resumed.First().Terminal), "same committed timestamps");
        Check(entry.State == 73 && entry.Attempt == 1 && entry.At >= seed.Due, "single first-attempt physical entry");
        if (workers.Length == 1)
            Check(resumed.Single().Started > seed.Due, "cold outage");
        else
            Check(resumed.All(x => x.Ready < seed.Due && x.Stopped > entry.At), "both hosts active across timer");
        Print("PASS", new
        {
            provider,
            image,
            schema,
            source,
            workers,
            seed.Instance,
            seed.Due,
            seedPid = seed.Pid,
            resumedPids = resumed.Select(x => x.Pid),
            entry.Pid,
            Winner = resumed.Single(x => x.Pid == entry.Pid).Flavor,
            entry.Attempt,
            entry.Operation,
            Entries = 1,
            Output = 73,
            Terminals = 1,
            OutageMs = Math.Round((resumed.Min(x => x.Started) - exit).TotalMilliseconds),
            ReadyRelativeToDueMs = resumed.Select(x => Math.Round((x.Ready - seed.Due).TotalMilliseconds)),
            FireAfterDueMs = Math.Round((resumed.First().Fired!.Value - seed.Due).TotalMilliseconds),
            EntryAfterDueMs = Math.Round((entry.At - seed.Due).TotalMilliseconds),
            TerminalAfterDueMs = Math.Round((resumed.First().Terminal!.Value - seed.Due).TotalMilliseconds)
        });
    }
}

static async Task<Report> SpawnAsync(string provider, string schema, string flavor, string role, string connection, CancellationToken ct)
{
    var path = Path.GetFullPath(Path.Combine(flavor, "Mixed", "bin", "Release", "net10.0", "Mixed.dll"));
    var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in new[] { path, "worker", provider, schema, flavor, role }) info.ArgumentList.Add(arg);
    info.Environment["ORCA_MIXED_CONNECTION"] = connection;
    using var process = Process.Start(info)!;
    var result = process.StandardOutput.ReadToEndAsync(ct);
    var errors = process.StandardError.ReadToEndAsync(ct);
    try
    {
        await process.WaitForExitAsync(ct);
        var lines = (await result).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _ = await errors;
        foreach (var line in lines.Where(x => x.StartsWith("REPORT ") || x.StartsWith("ERROR ") || x.StartsWith("READY "))) Console.WriteLine(line);
        Check(process.ExitCode == 0, $"worker {provider} {schema} {flavor} {role} failed");
        var report = JsonSerializer.Deserialize<Report>(lines.Single(x => x.StartsWith("REPORT "))[7..])!;
        Check(report.Pid == process.Id, "PID");
        return report;
    }
    finally
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }
}
static async Task RunWorker(string provider, string schema, string flavor, string role, CancellationToken ct)
{
    var started = DateTimeOffset.UtcNow;
    var conn = Environment.GetEnvironmentVariable("ORCA_MIXED_CONNECTION")!;
    var step = new Lookup();
    var definition = Workflow.Durable<int>(DefinitionId.Parse("b41e7bcc-665f-406c-94aa-97f4b7162ed5"), DefinitionVersion.Initial)
        .Init<int>(x => x).Delay(TimeSpan.FromSeconds(6)).Then<Lookup>().End(x => x.Value).Build();
    var builder = Host.CreateEmptyApplicationBuilder(null);
    builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(step);
    if (provider == "PostgreSql")
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(conn, schema));
    else
        builder.Services.AddOrcaCoreSqlServerDurableProvider(new(conn, schema));
    builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
        ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("mixed"), Pools = [] }
    }).AddWorkflow(definition);
    using var host = builder.Build();
    await host.StartAsync(ct);
    var ready = DateTimeOffset.UtcNow;
    var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
    var store = host.Services.GetRequiredService<IWorkflowEventStore>();
    Print("READY", new { provider, schema, flavor, role, ready, pid = Environment.ProcessId });
    int? output = null;
    InstanceId id;
    if (role == "seed")
        id = (await registry.StartOrGetAsync(73, StartIdempotencyKey.Create("cold"), ct)).GetHandleOrThrow().InstanceId;
    else
    {
        id = InstanceId.Parse(role);
        // Observe history only until completion; no active wake, start or redrive from the supervisor.
        while (!(await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, ct)).OfType<WorkflowTerminalEvent>().Any())
            await Task.Delay(125, ct);
        var instance = await registry.GetInstanceAsync(id, ct);
        output = await instance.WaitForOutputAsync(ct);
    }
    await host.StopAsync(ct);
    var stopped = DateTimeOffset.UtcNow;
    var events = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, ct);
    var timer = events.OfType<WorkflowTimerScheduledEvent>().Single();
    var fired = events.OfType<WorkflowTimerFiredEvent>().SingleOrDefault();
    var terminal = events.OfType<WorkflowTerminalEvent>().SingleOrDefault();
    Check(fired == null || fired.TimerId.Equals(timer.TimerId), "matching timer fire");
    var engine = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "OrcaCore.Engine.Durable");
    var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(engine.Location)));
    Print("REPORT", new Report(provider, schema, flavor, role, Environment.ProcessId, sha, started, ready, stopped, id.Value,
        registry.DefinitionFingerprint.Value, timer.TimerId.Value.ToString()!, timer.FireAt, fired?.OccurredAt,
        step.Entries.ToArray(), events.OfType<WorkflowStepCompletedEvent>().Select(e => e.StepPath).ToArray(), output,
        events.OfType<WorkflowTerminalEvent>().Count(), terminal?.Status.ToString(), terminal?.OccurredAt));
}
sealed class CheckFailure(string invariant) : Exception(invariant);
sealed record Report(string Provider, string Scenario, string Flavor, string Role, int Pid, string EngineSha256,
    DateTimeOffset Started, DateTimeOffset Ready, DateTimeOffset Stopped, Guid Instance, string Fingerprint, string Timer,
    DateTimeOffset Due, DateTimeOffset? Fired, Entry[] Entries, string[] CompletedPaths, int? Output, int Terminals, string? Status, DateTimeOffset? Terminal);
sealed record Entry(int Pid, int State, int Attempt, string Operation, DateTimeOffset At);
sealed class Lookup : IStep<int>
{
    public ConcurrentQueue<Entry> Entries { get; } = new();
    public async ValueTask<StepResult> ExecuteAsync(StepContext<int> ctx, CancellationToken token)
    {
        Entries.Enqueue(new(Environment.ProcessId, ctx.State, ctx.Execution.AttemptNumber, ctx.Execution.OperationId.Value, DateTimeOffset.UtcNow));
        await Task.Delay(1400, token); // another host has time to poll while the selected owner is active
        return new StepResult.Completed();
    }
}
sealed class Lifecycle : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
}
