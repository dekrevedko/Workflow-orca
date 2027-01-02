using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore;
using OrcaCore.Hosting;

if (args is not ([] or ["--real"] or ["--break-rate"]))
    throw new ArgumentException("Pass --real for wall time or --break-rate for a negative control.");
var real = args.Contains("--real");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(real ? 100 : 25));
await Task.WhenAll(new[] { "total", "lanes", "combined", "independent" }.Select(Exercise));

async Task Exercise(string mode)
{
    var token = timeout.Token;
    var minute = TimeSpan.FromMinutes(1);
    var orders = ExecutionResourceName.Create("orders");
    var exports = ExecutionResourceName.Create("exports");
    var capacity = mode == "lanes" ? 40 : 10;
    var clock = real ? TimeProvider.System : new FakeTimeProvider();
    var probe = new Probe(clock);
    var limit = args.Contains("--break-rate") && mode == "total" ? 11 : 10;
    var catalog = ExecutionResourceCatalog.Create(resources =>
    {
        var local = resources.For(orders).OnThisHost();
        switch (mode)
        {
            case "total":
                local.MaxStarts(limit, minute);
                break;
            case "lanes":
                local.MaxConcurrent(4).MaxStartsPerLane(10, minute);
                break;
            case "combined":
                local.MaxConcurrent(4).MaxStarts(10, minute).ForClass("slow").MaxConcurrent(2);
                break;
            case "independent":
                local.MaxConcurrent(4);
                resources.For(exports).OnThisHost().MaxConcurrent(2);
                break;
        }
    });
    var services = new ServiceCollection().AddSingleton(probe).AddSingleton<TimeProvider>(clock)
        .AddTransient<SaveOrder>().AddTransient<RebuildInvoice>();
    services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
        TransientPools = [],
        ExecutionResources = catalog
    });
    await using var provider = services.BuildServiceProvider();
    var registry = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
    EphemeralWorkflowBuilder<int, int> NewJob() => Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(id => id);
    var regular = registry.Register(NewJob().Then<SaveOrder>().UsingResource(orders)
        .End(state => state.Value).Build()).GetHandleOrThrow();
    var withSlow = mode is "combined" or "independent";
    var slow = !withSlow ? null : registry.Register((mode == "combined"
        ? NewJob().Then<RebuildInvoice>().UsingResource(orders, "slow")
        : NewJob().Then<RebuildInvoice>().UsingResource(exports))
        .End(state => state.Value).Build()).GetHandleOrThrow();

    async Task RunJob(int id, bool rebuild)
    {
        var definition = rebuild ? slow! : regular;
        var job = (await definition.StartOrGetAsync(id, StartIdempotencyKey.Create($"request-{id}"), token))
            .GetHandleOrThrow();
        if (await job.WaitForOutputAsync(token) != id) throw new InvalidOperationException("Unexpected result.");
        probe.Finished.Release();
    }

    // Hold the first group until the expected mix has actually entered.
    var count = mode == "independent" ? 6 : capacity + 1;
    var slowCount = mode switch { "combined" => 3, "independent" => 2, _ => 0 };
    var held = mode switch { "total" => 10, "independent" => 6, _ => 4 };
    var jobs = new List<Task>();
    var start = clock.GetTimestamp();
    try
    {
        for (int id = 1; id <= slowCount; ++id) jobs.Add(RunJob(id, true));
        if (withSlow)
            for (int i = 0; i < 2; ++i) await probe.Entered.WaitAsync(token);
        for (int id = slowCount + 1; id <= count; ++id) jobs.Add(RunJob(id, false));
        for (int i = withSlow ? 2 : 0; i < held; ++i) await probe.Entered.WaitAsync(token);
        if (probe.Active != held || probe.Slow != (withSlow ? 2 : 0))
            throw new InvalidOperationException($"Unexpected mix for {mode}.");
    }
    finally { probe.Release.TrySetResult(); }

    if (mode != "independent")
    {
        for (int i = 0; i < capacity; ++i) await probe.Finished.WaitAsync(token);
        if (clock is FakeTimeProvider fake)
        {
            fake.Advance(minute - TimeSpan.FromMilliseconds(1));
            if (probe.Starts.Count != capacity) throw new InvalidOperationException($"Early start for {mode}.");
            fake.Advance(TimeSpan.FromMilliseconds(1));
        }
    }
    await Task.WhenAll(jobs).WaitAsync(token);
    var elapsed = probe.Starts.Select(t => clock.GetElapsedTime(start, t).TotalMilliseconds).Order().ToArray();
    if (elapsed.Length != count || probe.Active != 0 || probe.Slow != 0 ||
        probe.Peak != held || probe.PeakSlow != (withSlow ? 2 : 0))
        throw new InvalidOperationException($"Unexpected peak or unfinished work for {mode}.");
    if (mode != "independent" && (elapsed[^1] < 60000 || (!real && elapsed[^1] != 60000)
        || elapsed.Take(capacity).Any(ms => ms >= 60000)))
        throw new InvalidOperationException($"Incorrect rolling boundary for {mode}.");
    Console.WriteLine(JsonSerializer.Serialize(new { mode, real, count, probe.Peak, probe.PeakSlow,
        firstMinute = elapsed.Count(ms => ms < 60000), lastEntryMs = elapsed[^1], remaining = probe.Active }));
}

sealed class SaveOrder(Probe probe) : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) =>
        probe.ExecuteAsync(false, token);
}

sealed class RebuildInvoice(Probe probe) : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) =>
        probe.ExecuteAsync(true, token);
}

sealed class Probe(TimeProvider clock)
{
    private readonly object gate = new();
    public readonly ConcurrentQueue<long> Starts = new();
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly SemaphoreSlim Entered = new(0), Finished = new(0);
    public int Active, Peak, Slow, PeakSlow;

    public async ValueTask<StepResult> ExecuteAsync(bool slow, CancellationToken token)
    {
        lock (gate)
        {
            Starts.Enqueue(clock.GetTimestamp());
            Peak = Math.Max(Peak, ++Active);
            if (slow) PeakSlow = Math.Max(PeakSlow, ++Slow);
        }
        Entered.Release();
        try
        {
            await Release.Task.WaitAsync(token);
            return new StepResult.Completed();
        }
        finally { lock (gate) { --Active; if (slow) --Slow; } }
    }
}
