using Microsoft.Coyote;
using Microsoft.Coyote.Rewriting;
using Microsoft.Coyote.Specifications;
using Microsoft.Coyote.SystematicTesting;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Verification.CoyoteProbe;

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
else if (args is ["lane"])
{
    if (!RewritingEngine.IsAssemblyRewritten(typeof(InstanceExecutionLane).Assembly))
        throw new InvalidOperationException("Missing engine rewrite.");
    using var probe = TestingEngine.Create(config, Lane);
    probe.Run();
    Console.WriteLine(probe.GetReport());
    if (!string.IsNullOrEmpty(probe.ReproducibleTrace))
        File.WriteAllText("lane.trace", probe.ReproducibleTrace);
    probe.ThrowIfBugFound();
    if (probe.TestReport.InternalErrors.Count != 0 || probe.TestReport.NumOfExploredFairPaths != 25)
        throw new InvalidOperationException("Incomplete lane exploration.");
    if (probe.TestReport.UncontrolledInvocations.Count != 0)
        throw new InvalidOperationException("Uncontrolled lane calls.");
}
else if (args is ["arbitration"])
{
    if (!RewritingEngine.IsAssemblyRewritten(typeof(InstanceExecutionLane).Assembly))
        throw new InvalidOperationException("Missing engine rewrite.");

    const int iterations = 100;
    int eventWins = 0, timeoutWins = 0;
    async Task Explore()
    {
        if (await WaitArbitration.RunAsync())
            eventWins++;
        else
            timeoutWins++;
    }

    using var probe = TestingEngine.Create(config.WithTestingIterations(iterations), Explore);
    probe.Run();
    Console.WriteLine(probe.GetReport());
    if (!string.IsNullOrEmpty(probe.ReproducibleTrace))
        File.WriteAllText("arbitration.trace", probe.ReproducibleTrace);
    probe.ThrowIfBugFound();
    if (probe.TestReport.InternalErrors.Count != 0 ||
        probe.TestReport.UncontrolledInvocations.Count != 0 ||
        probe.TestReport.NumOfExploredFairPaths != iterations ||
        eventWins + timeoutWins != iterations)
        throw new InvalidOperationException("Incomplete or uncontrolled wait arbitration exploration.");
    if (eventWins == 0 || timeoutWins == 0)
        throw new InvalidOperationException($"Missing arbitration outcome. Event wins: {eventWins}, timeout wins: {timeoutWins}.");
    Console.WriteLine($"Wait arbitration outcomes. Event wins: {eventWins}, timeout wins: {timeoutWins}.");
}
else throw new ArgumentException("Expected control, lane, or arbitration.");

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
