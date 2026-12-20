using Microsoft.Coyote;
using Microsoft.Coyote.Rewriting;
using Microsoft.Coyote.Specifications;
using Microsoft.Coyote.SystematicTesting;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Verification.CoyoteProbe;

if (args is ["native-shutdown"])
{
    if (RewritingEngine.IsAssemblyRewritten(typeof(Program).Assembly) ||
        RewritingEngine.IsAssemblyRewritten(typeof(InstanceExecutionLane).Assembly))
        throw new InvalidOperationException("Native shutdown requires both original assemblies.");
    int evicted = 0, continuationFirst = 0;
    for (var i = 0; i < 100; i++)
    {
        var outcome = await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.ConcurrentEviction)
            .WaitAsync(TimeSpan.FromSeconds(10));
        if (outcome.LaneEvictions == 2) evicted++;
        if (outcome.ContinuationFirst) continuationFirst++;
    }
    Console.WriteLine($"Native shutdown with lane eviction allowed: 100 completed, {evicted} crossed lane lifetimes, " +
        $"{continuationFirst} continuation first, {100 - continuationFirst} shutdown first.");
    await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.EvictedBeforeStop).WaitAsync(TimeSpan.FromSeconds(10));
    Console.WriteLine("Native shutdown after observed eviction: both lane lifetimes settled.");
    var running = await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.ContinuationRunning).WaitAsync(TimeSpan.FromSeconds(10));
    if (!running.ContinuationFirst) throw new InvalidOperationException("Shutdown interrupted an admitted continuation.");
    Console.WriteLine("Native shutdown during a suspended continuation: continuation committed before cancellation.");
    for (var i = 0; i < 100; i++)
    {
        var committed = await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.ContinuationHostDrain)
            .WaitAsync(TimeSpan.FromSeconds(10));
        if (!committed.ContinuationFirst) throw new InvalidOperationException("Shutdown lost the committed continuation.");
    }
    Console.WriteLine("Native shutdown after continuation commit: 100 settled instances and drained hosts.");
    return;
}

if (!RewritingEngine.IsAssemblyRewritten(typeof(Program).Assembly))
    throw new InvalidOperationException("Run the scratch rewrite first.");

const string marker = "probe: lost increment";
var config = Configuration.Create().WithTestingIterations(25).WithRandomGeneratorSeed(17)
    .WithPartiallyControlledConcurrencyAllowed(false);
if (args is ["control"])
{
    using var search = TestingEngine.Create(config, Race);
    search.Run();
    RequireMarker(search);
    File.WriteAllText("control.trace", search.ReproducibleTrace);
    using var replay = TestingEngine.Create(Configuration.Create()
        .WithPartiallyControlledConcurrencyAllowed(false)
        .WithReproducibleTrace(File.ReadAllText("control.trace")), Race);
    replay.Run();
    RequireMarker(replay);
    Console.WriteLine("Seeded race detected and replayed.");
}
else
{
    if (!RewritingEngine.IsAssemblyRewritten(typeof(InstanceExecutionLane).Assembly))
        throw new InvalidOperationException("Missing engine rewrite.");

    switch (args)
    {
        case ["lane"]:
            RunStrictProbe("lane", 25, Lane);
            break;
        case ["arbitration"]:
            ExploreBoth("arbitration", WaitArbitration.RunAsync, "Wait arbitration", "Event wins", "timeout wins");
            break;
        case ["shutdown"]:
            RunStrictProbe("shutdown", 100, async () =>
            {
                var queued = await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.ResidentLane);
                Specification.Assert(!queued.ContinuationFirst, "Queued shutdown must precede a queued continuation.");
            });
            Console.WriteLine("Shutdown handoff. Queued stop took priority on all 100 paths.");
            break;
        case ["shutdown-committed"]:
            RunStrictProbe("shutdown-committed", 100, async () =>
            {
                var committed = await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.ContinuationCommitted);
                Specification.Assert(committed.ContinuationFirst, "Shutdown lost the committed continuation.");
            });
            break;
        case ["shutdown-drain"]:
            RunStrictProbe("shutdown-drain", 100, async () =>
            {
                var committed = await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.ContinuationHostDrain);
                Specification.Assert(committed.ContinuationFirst, "Shutdown lost the committed continuation.");
            });
            break;
        case ["shutdown-polling"]:
            RunStrictProbe("shutdown-polling", 100, async () =>
            {
                var committed = await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.ContinuationPolling);
                Specification.Assert(committed.ContinuationFirst, "Shutdown lost the committed continuation.");
            });
            break;
        case ["shutdown-free"]:
            ExploreBoth("shutdown-free", async () => (await OwnershipSchedules.ShutdownAsync(ShutdownSchedule.ConcurrentEviction)).ContinuationFirst,
                "Shutdown handoff with lane eviction", "Continuation first", "shutdown first");
            break;
        case ["cancellation"]:
            ExploreBoth("cancellation", OwnershipSchedules.CancellationAsync, "Cancellation race", "Cancellation wins", "completion wins");
            break;
        case ["capacity"]:
            ExploreBoth("capacity", OwnershipSchedules.CapacityAsync, "Capacity release", "Logical disposal first", "physical settlement first");
            break;
        default:
            throw new ArgumentException("Expected control, lane, arbitration, shutdown, cancellation, capacity, shutdown-free, shutdown-committed, shutdown-drain, or shutdown-polling.");
    }
}

void RunStrictProbe(string name, int iterations, Func<Task> test)
{
    using var probe = TestingEngine.Create(config.WithTestingIterations((uint)iterations), test);
    probe.Run();
    Console.WriteLine(probe.GetReport());
    if (!string.IsNullOrEmpty(probe.ReproducibleTrace))
        File.WriteAllText($"{name}.trace", probe.ReproducibleTrace);
    if (!string.IsNullOrEmpty(probe.ReadableTrace))
        File.WriteAllText($"{name}.log", probe.ReadableTrace);
    probe.ThrowIfBugFound();
    if (probe.TestReport.InternalErrors.Count != 0 ||
        probe.TestReport.UncontrolledInvocations.Count != 0 ||
        probe.TestReport.NumOfExploredFairPaths != iterations)
        throw new InvalidOperationException($"Incomplete or uncontrolled {name} exploration.");
}

void ExploreBoth(string name, Func<Task<bool>> test, string title, string firstLabel, string secondLabel)
{
    const int iterations = 100;
    int first = 0, second = 0;
    RunStrictProbe(name, iterations, async () =>
    {
        if (await test())
            first++;
        else
            second++;
    });
    var outcomes = $"{title} outcomes. {firstLabel}: {first}, {secondLabel}: {second}.";
    if (first + second != iterations || first == 0 || second == 0)
        throw new InvalidOperationException($"Incomplete outcome coverage. {outcomes}");
    Console.WriteLine(outcomes);
}

static void RequireMarker(TestingEngine engine)
{
    if (engine.TestReport.InternalErrors.Count != 0 || !engine.TestReport.BugReports.Any(b => b.Contains(marker, StringComparison.Ordinal))
        || engine.TestReport.UncontrolledInvocations.Count != 0)
        throw new InvalidOperationException(engine.GetReport());
}

static async Task Race()
{
    int count = 0;
    async Task Increment()
    {
        int before = count;
        await Task.Yield();
        count = before + 1;
    }
    var a = Task.Run(Increment);
    var b = Task.Run(Increment);
    await a;
    await b;
    Specification.Assert(count == 2, marker);
}

static async Task Lane()
{
    var lane = new InstanceExecutionLane();
    var id = InstanceId.Parse("0190f57c-6e62-7a10-8234-220ad176aaaf");
    int active = 0, done = 0;
    async Task Body(CancellationToken token)
    {
        Specification.Assert(Interlocked.Increment(ref active) == 1, "Concurrent same-instance execution");
        await Task.Yield();
        Interlocked.Increment(ref done);
        Interlocked.Decrement(ref active);
    }
    Task Submit() => lane.RunAsync(id, Body, CancellationToken.None);
    var a = Task.Run(Submit);
    var b = Task.Run(Submit);
    await a;
    await b;
    Specification.Assert(done == 2 && active == 0, "Missing completion");
}
