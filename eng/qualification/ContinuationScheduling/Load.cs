using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;
using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;

await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
await db.StartAsync();
foreach (var outage in new[] { false, true })
{
    var schema = outage ? "interrupted" : "healthy";
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(160));
    var token = limit.Token;
    await using var conn = new NpgsqlConnection(db.GetConnectionString());
    await conn.OpenAsync(token);
    await using var create = new NpgsqlCommand($"create schema {schema}", conn);
    await create.ExecuteNonQueryAsync(token);
    const int count = 32;
    var measure = new Sample();
    var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(x => x).Delay(TimeSpan.FromSeconds(1)).Then<Sample>().End(x => x.Value).Build();
    var claims = new Stats();
    IHost Worker()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(measure);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), schema));
        var existing = builder.Services.Single(d => d.ServiceType == typeof(IWorkflowOutboxStore));
        builder.Services.Remove(existing);
        builder.Services.AddSingleton<IWorkflowOutboxStore>(sp => new Meter(
            (IWorkflowOutboxStore)(existing.ImplementationInstance ?? existing.ImplementationFactory!(sp)), claims));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("test"), Pools = [] }
        }).AddWorkflow(flow);
        return builder.Build();
    }
    using var first = Worker();
    var proc = System.Diagnostics.Process.GetCurrentProcess();
    var cpu = proc.TotalProcessorTime;
    await first.StartAsync(token);
    if (outage)
        foreach (var svc in first.Services.GetServices<IHostedService>().OfType<BackgroundService>()) await svc.StopAsync(token);
    var submission = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
    var handles = await Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
        (await submission.StartOrGetAsync(i, StartIdempotencyKey.Create($"num{i}"), token)).GetHandleOrThrow()));
    using var second = outage ? Worker() : null;
    if (outage)
    {
        await first.StopAsync(token);
        await Task.Delay(4000, token);
        await second!.StartAsync(token);
    }
    var host = second ?? first;
    var current = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
    var store = host.Services.GetRequiredService<IWorkflowEventStore>();
    var outputs = await Task.WhenAll(handles.Select(async h => await (await current.GetInstanceAsync(h.InstanceId, token)).WaitForOutputAsync(token)));
    if (!outputs.SequenceEqual(Enumerable.Range(0, count)) || measure.ByKey.Count != count || measure.Calls != count) throw new Exception("outputs or calls");
    await Task.Delay(2100, token);
    await host.StopAsync(token);
    var millis = (proc.TotalProcessorTime - cpu).TotalMilliseconds;
    var entry = new List<double>();
    foreach (var i in outputs)
    {
        var events = await store.LoadTailAsync(new WorkflowStreamId(handles[i].InstanceId), StreamVersion.Empty, token);
        if (events.OfType<WorkflowTerminalEvent>().Count() != 1) throw new Exception("terminal");
        var timer = events.OfType<WorkflowTimerScheduledEvent>().Single();
        entry.Add((measure.ByKey[i] - timer.FireAt).TotalMilliseconds);
    }
    entry.Sort(); claims.Age.Sort();
    Console.WriteLine("PERF " + JsonSerializer.Serialize(new
    {
        outage,
        count,
        cpuMs = millis,
        claims.Requests,
        claims.Limit,
        claims.Rows,
        claims.PeakLeases,
        claims.PeakKeys,
        remaining = claims.Held.Count,
        measure.Calls,
        peakBodies = measure.Peak,
        entry,
        claims.Age
    }));
}

sealed class Stats
{
    public int Requests, Limit, Rows, PeakLeases, PeakKeys;
    public List<double> Age = new();
    public Dictionary<(OutboxRecordId, int), Guid> Held = new();
}
sealed class Meter(IWorkflowOutboxStore store, Stats s) : IWorkflowOutboxStore
{
    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int count, CancellationToken t) => store.ClaimAsync(count, t);
    public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest req, CancellationToken t)
    {
        var rows = await store.ClaimAsync(req, t);
        if (req.KindSelector?.Include?.Contains(OutboxKinds.Continue) == true) lock (s)
        {
            s.Requests++; s.Limit = Math.Max(s.Limit, req.MaxCount);
            foreach (var row in rows)
            {
                var sig = DurableContinuationSignal.Deserialize(row.Payload);
                s.Age.Add((DateTimeOffset.UtcNow - sig.OccurredAt).TotalMilliseconds);
                s.Held[(row.OutboxRecordId, row.DispatchAttempt)] = sig.InstanceId.Value;
                s.Rows++;
            }
            s.PeakLeases = Math.Max(s.PeakLeases, s.Held.Count);
            s.PeakKeys = Math.Max(s.PeakKeys, s.Held.Values.Distinct().Count());
        }
        return rows;
    }
    public Task<OrcaCore.Abstractions.Primitives.Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken t) => store.GetStateAsync(id, t);
    private async Task<bool> Done(OutboxRecordId id, int a, Task<bool> task)
    {
        var ok = await task;
        if (ok) lock (s) s.Held.Remove((id, a));
        return ok;
    }
    public Task<bool> ReleaseAsync(OutboxRecordId id, int a, CancellationToken t) => Done(id, a, store.ReleaseAsync(id, a, t));
    public Task<bool> MarkAsync(OutboxRecordId id, int a, OutboxRecordState state, CancellationToken t) => Done(id, a, store.MarkAsync(id, a, state, t));
    public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int a, string c, string? d, CancellationToken t) => Done(id, a, store.MarkPoisonedAsync(id, a, c, d, t));
}
sealed class Sample : IStep<int>
{
    public int Calls, Peak;
    private int active;
    public ConcurrentDictionary<int, DateTimeOffset> ByKey = new();
    public async ValueTask<StepResult> ExecuteAsync(StepContext<int> ctx, CancellationToken token)
    {
        lock (ByKey) { Calls++; Peak = Math.Max(Peak, ++active); ByKey.TryAdd(ctx.State, DateTimeOffset.UtcNow); }
        try { await Task.Delay(80, token); return new StepResult.Completed(); }
        finally { lock (ByKey) active--; }
    }
}
sealed class Lifecycle : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
}
