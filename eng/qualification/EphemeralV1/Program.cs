using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Hosting;

if (args.Length != 1 || !int.TryParse(args[0], out var minutes) || minutes is < 0 or > 720)
    throw new ArgumentException("Specify the minimum duration in minutes (0 to 720).");

var services = new ServiceCollection();
var catalog = services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
{
    StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
    TerminalRetention = EphemeralTerminalRetentionPolicy.Create(64, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10)),
    TransientPools = []
});
var effects = 0;
var timed = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
    .Init<int>(n => n)
    .Delay(TimeSpan.FromSeconds(1))
    .Then(_ => { Interlocked.Increment(ref effects); return ValueTask.CompletedTask; })
    .End(value => value.Value + 1).Build();
var joined = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
    .Init<int>(n => n)
    .Parallel<int>(branches => branches
        .Branch<int>(AuthoredBranchId.Create("double"), s => s.Value, branch => branch.Return(s => s.Value * 2))
        .Branch<int>(AuthoredBranchId.Create("increment"), s => s.Value, branch => branch.Return(s => s.Value + 1)))
    .WhenAll((_, results) => results.Sum(r => r.Result))
    .Then(_ => { Interlocked.Increment(ref effects); return ValueTask.CompletedTask; })
    .End(value => value.Value).Build();
var parked = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
    .Init<int>(n => n)
    .Wait(WorkflowEventContract.Create(EventName.Create("Resume"), EventContractVersion.Initial),
        s => CorrelationId.Create($"cancel-{s.Value}"))
    .End().Build();
catalog.AddWorkflow(timed).AddWorkflow(joined).AddWorkflow(parked);
await using var provider = services.BuildServiceProvider();
var registry = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
var timer = registry.GetRequiredHandle(timed.Reference);
var parallel = registry.GetRequiredHandle(joined.Reference);
var waits = registry.GetRequiredHandle(parked.Reference);
var lifetime = provider.GetRequiredService<IEphemeralWorkflowHostLifetime>();
using var process = Process.GetCurrentProcess();
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(minutes + 5));
var token = deadline.Token;
var clock = new Stopwatch();
double previousEnd = 0;
var next = 0;
var window = 0;
WorkflowInstanceHandle<int>? oldest = null;
Log(new { stage = "start", minutes, pid = process.Id, runtime = Environment.Version.ToString(), utc = DateTimeOffset.UtcNow });
clock.Start();
do
{
    using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
    guard.CancelAfter(TimeSpan.FromSeconds(100));
    var start = previousEnd;
    var samples = new List<Sample>(48);
    var cancellations = 0;
    WorkflowInstanceHandle<int>? first = null;
    for (var wave = 0; wave < 4; wave++)
    {
        var work = Enumerable.Range(next, 12).Select(n => Execute(n, guard.Token)).ToArray();
        var cancel = CancelWait(next, guard.Token);
        next += 12;
        try
        {
            await Task.WhenAll(work.Cast<Task>().Append(cancel)).WaitAsync(guard.Token);
        }
        catch
        {
            Log(new { stage = "failed", window = window + 1, wave, cancelledWait = cancel.Status.ToString(),
                tasks = work.Select((task, i) => new { n = next - 12 + i, status = task.Status.ToString() }) });
            throw;
        }
        cancellations++;
        foreach (var task in work)
        {
            var (sample, handle) = await task;
            first ??= handle;
            samples.Add(sample);
        }
    }
    if (oldest is not null)
    {
        try
        {
            await oldest.WaitForOutputAsync(guard.Token);
            throw new InvalidOperationException("The oldest instance survived count pressure.");
        }
        catch (WorkflowInstanceNotFoundException) { }
    }
    oldest = first;
    var elapsed = clock.Elapsed.TotalSeconds;
    previousEnd = elapsed;
    var throughput = 48 / (elapsed - start);
    var timerP95 = P95(samples, true);
    var joinP95 = P95(samples, false);
    process.Refresh();
    Log(new { stage = "window", window = ++window, start, elapsed, throughput, timerP95, joinP95,
        cancellations, effects, pid = process.Id, workingSet = process.WorkingSet64,
        privateBytes = process.PrivateMemorySize64, managedBytes = GC.GetTotalMemory(false), samples });
    Require(effects == next, "Window effect count mismatch.");
#if !FIRST_RELEASE_ADVISORIES
    Require(throughput >= .5 && timerP95 <= 25 && joinP95 <= 25, "Window gate failed.");
#endif
} while (previousEnd < minutes * 60 || window < 2);

var stop = Stopwatch.StartNew();
var result = await lifetime.StopAsync(TimeSpan.FromSeconds(60), token);
var drainSeconds = stop.Elapsed.TotalSeconds;
Require(result is EphemeralHostShutdownResult.Completed && drainSeconds <= 60 && effects == next, "Shutdown did not drain.");
Log(new { stage = "passed", pid = process.Id, window, effects, drainSeconds, utc = DateTimeOffset.UtcNow });

async Task<(Sample, WorkflowInstanceHandle<int>)> Execute(int n, CancellationToken ct)
{
    var start = Stopwatch.GetTimestamp();
    var fromTimer = n % 2 == 0;
    var definition = fromTimer ? timer : parallel;
    var key = StartIdempotencyKey.Create($"start-{n}");
    var accepted = await definition.StartOrGetAsync(n, key, ct);
    Require(accepted is WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted { WasExisting: false }, "Start rejected.");
    var handle = accepted.GetHandleOrThrow();
    var duplicate = await definition.StartOrGetAsync(n, key, ct);
    Require(duplicate is WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted { WasExisting: true }
        && duplicate.GetHandleOrThrow().InstanceId.Equals(handle.InstanceId), "Duplicate changed identity.");
    var output = await handle.WaitForOutputAsync(ct);
    await handle.WaitForSettlementAsync(ct);
    var final = await handle.GetSnapshotAsync(ct);
    var duration = Stopwatch.GetElapsedTime(start).TotalSeconds;
    Require(output == (fromTimer ? n + 1 : 3 * n + 1) && final.Status == WorkflowInstanceStatus.Completed &&
        final.ActiveWaits.Count == 0 && (!fromTimer || duration >= .95), "Invalid settlement or early timer.");
    return (new(n, handle.InstanceId.ToString(), output, duration), handle);
}

async Task CancelWait(int n, CancellationToken ct)
{
    var start = await waits.StartOrGetAsync(n, StartIdempotencyKey.Create($"wait-{n}"), ct);
    var h = start.GetHandleOrThrow();
    var snapshot = await h.GetSnapshotAsync(ct);
    Require(snapshot.Status == WorkflowInstanceStatus.Waiting && snapshot.ActiveWaits.Count == 1, "Missing event wait.");
    Require(await h.RequestCancellationAsync(ct) == WorkflowCancellationRequestStatus.Requested, "Cancellation rejected.");
    await h.WaitForSettlementAsync(ct);
    var final = await h.GetSnapshotAsync(ct);
    Require(final.Status == WorkflowInstanceStatus.Cancelled && final.ActiveWaits.Count == 0, "Cancellation left an active wait.");
}

static double P95(IEnumerable<Sample> rows, bool timer) =>
    rows.Where(x => (x.N % 2 == 0) == timer).Select(x => x.Seconds).Order().ElementAt(22);
static void Require(bool valid, string message)
{
    if (!valid) throw new InvalidOperationException(message);
}
static void Log(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
internal sealed record Sample(int N, string Id, int Output, double Seconds);
