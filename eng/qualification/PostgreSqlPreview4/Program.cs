using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var token = deadline.Token;
var connection = Environment.GetEnvironmentVariable("ORCA_PILOT_POSTGRES")
    ?? throw new InvalidOperationException("ORCA_PILOT_POSTGRES is required.");

if (args is ["--worker", var workerSchema])
{
    Require(workerSchema.StartsWith("orca_pilot_", StringComparison.Ordinal) &&
        Guid.TryParseExact(workerSchema["orca_pilot_".Length..], "N", out _), "Unexpected worker schema.");
    await using var worker = new PilotRuntime(connection, workerSchema);
    await worker.RunWorkerAsync(token);
    return;
}
Require(args.Length == 0, "Unexpected pilot arguments.");

var schema = $"orca_pilot_{Guid.NewGuid():N}";
await using (var database = new NpgsqlConnection(connection))
{
    await database.OpenAsync(token);
    await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", database);
    await create.ExecuteNonQueryAsync(token);
}
await using var pilot = new PilotRuntime(connection, schema);
var startedAt = Stopwatch.StartNew();
using var firstWorker = await Worker.StartAsync(schema, token);
var first = await StartAsync(pilot, 40, token);
var original = await ObserveHeldAsync(pilot, [first], token);
Require(original.EnteredPid == firstWorker.Pid, "The first worker did not enter the protected scope.");

using var survivor = await Worker.StartAsync(schema, token);
Require(firstWorker.Alive && survivor.Alive && firstWorker.Pid != survivor.Pid, "Expected two live worker processes.");
var remaining = await Task.WhenAll(StartAsync(pilot, 41, token), StartAsync(pilot, 42, token));
var all = new[] { first, remaining[0], remaining[1] };
var activeChildren = await EventuallyAsync("three active runs with one holder and two queued leases", async () =>
{
    var pool = await pilot.Pools.GetAsync(PilotRuntime.Pool, token);
    Require(pool.ConfiguredCapacity == 1 && pool.ReservedUnits <= 1 && pool.ResizeDebt == 0,
        "Pool exceeded its configured capacity.");
    if (!Matches(pool, reserved: 1, queued: 2)) return null;
    var active = await Task.WhenAll(all.Select(async run => await run.Handle.GetSnapshotAsync(token)));
    Require(active.All(snapshot => snapshot.Status == DagRunStatus.Running &&
        snapshot.Nodes[0] is { Status: DagNodeStatus.Running, ChildInstanceId: not null } &&
        snapshot.Nodes[1] is { Status: DagNodeStatus.Pending, ChildInstanceId: null }), "Unexpected DAG admission state.");
    return active.Select(snapshot => snapshot.Nodes[0].ChildInstanceId!).ToArray();
}, token);
Require(firstWorker.Alive && survivor.Alive, "A worker left before the two-host barrier.");
Require(activeChildren.Distinct().Count() == 3 && activeChildren[0].Equals(original.Child),
    "The runs did not own three distinct protected children.");
Require((await ObserveHeldAsync(pilot, all, token)) == original, "Contention changed the original lease.");
Record("competing", new
{
    schema, originalPid = firstWorker.Pid, survivorPid = survivor.Pid,
    runs = all.Select((run, index) => new { run.Number, runId = run.Handle.RunId.Value, child = activeChildren[index].Value }),
    reserved = 1, queued = 2, original.Wait, original.Ticket, original.ProviderGeneration
});

var crash = Stopwatch.StartNew();
await firstWorker.KillAsync(token);
Require(!firstWorker.Alive && survivor.Alive, "The crash did not leave the survivor running.");
await using var recovered = new PilotRuntime(connection, schema);
var reopened = await Task.WhenAll(all.Select(async run =>
    run with { Handle = await recovered.DagDefinition.GetRunAsync(run.Handle.RunId, token) }));
for (var i = 0; i < reopened.Length; i++)
{
    var run = reopened[i];
    var snapshot = await run.Handle.GetSnapshotAsync(token);
    Require(snapshot.RunId.Equals(all[i].Handle.RunId) && Equals(snapshot.Nodes[0].ChildInstanceId, activeChildren[i]),
        "Reopen changed the run or child identity.");
    var replay = await recovered.DagDefinition.StartOrGetAsync(run.Number, Key(run.Number), token);
    Require(replay is DagStartResult.Accepted { WasExisting: true } &&
        replay.GetHandleOrThrow().RunId.Equals(all[i].Handle.RunId), "A start key was rebound after worker loss.");
}
Require(await ObserveHeldAsync(recovered, reopened, token) == original &&
    Matches(await recovered.Pools.GetAsync(PilotRuntime.Pool, token), reserved: 1, queued: 2),
    "Worker loss changed the held wait, ticket, or competing queue.");
Record("crash-reopened", new { stoppedPid = firstWorker.Pid, survivorPid = survivor.Pid,
    runId = reopened[0].Handle.RunId.Value, child = original.Child.Value, original.Wait, original.Ticket, original.ProviderGeneration, reserved = 1, queued = 2 });

var callbackServices = new ServiceCollection();
callbackServices.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, schema));
callbackServices.AddOrcaCoreDurableEventIngress();
await using var callbacks = callbackServices.BuildServiceProvider();
var ingress = callbacks.GetRequiredService<IWorkflowEventIngress>();
var firstRelease = Stopwatch.StartNew();
var firstOutput = await ReleaseAndFinishAsync(recovered, ingress, reopened[0], original,
    survivor.Pid, token);
var recoveryTime = crash.Elapsed.TotalMilliseconds;
Record("survivor-completed", new { runId = reopened[0].Handle.RunId.Value, child = original.Child.Value,
    firstOutput.Number, firstOutput.EnteredPid, firstOutput.ResumedPid, crashToTerminalMs = recoveryTime });

var next = await ObserveHeldAsync(recovered, reopened[1..], token);
var firstHandoffMs = firstRelease.Elapsed.TotalMilliseconds;
Require(next.EnteredPid == survivor.Pid && next.Ticket != original.Ticket &&
    next.Child.Equals(activeChildren[Array.FindIndex(all, run => run.Number == next.Number)]) &&
    Matches(await recovered.Pools.GetAsync(PilotRuntime.Pool, token), reserved: 1, queued: 1),
    "The survivor did not admit exactly one queued holder with a fresh ticket.");

var replacementStart = Stopwatch.StartNew();
using var replacement = await Worker.StartAsync(schema, token);
Require(replacement.Pid != firstWorker.Pid && replacement.Pid != survivor.Pid && survivor.Alive,
    "The replacement did not overlap the surviving worker.");
Record("replacement-ready", new { replacementPid = replacement.Pid, survivorPid = survivor.Pid,
    readyMs = replacementStart.Elapsed.TotalMilliseconds, firstHandoffMs, child = next.Child.Value,
    next.Wait, next.Ticket, next.ProviderGeneration, reserved = 1, queued = 1 });

// Hand the remainder to the replacement to make its participation deterministic.
await survivor.StopAsync(token);
Require(await ObserveHeldAsync(recovered, reopened[1..], token) == next &&
    Matches(await recovered.Pools.GetAsync(PilotRuntime.Pool, token), reserved: 1, queued: 1),
    "The graceful survivor stop changed the successor's wait or lease.");
var nextRun = reopened.Single(run => run.Number == next.Number);
var secondRelease = Stopwatch.StartNew();
var nextOutput = await ReleaseAndFinishAsync(recovered, ingress, nextRun, next, replacement.Pid, token);
var finalRun = reopened[1..].Single(run => run.Number != next.Number);
var final = await ObserveHeldAsync(recovered, [finalRun], token);
var secondHandoffMs = secondRelease.Elapsed.TotalMilliseconds;
Require(final.EnteredPid == replacement.Pid && final.Ticket != original.Ticket && final.Ticket != next.Ticket &&
    final.Child.Equals(activeChildren[Array.FindIndex(all, run => run.Number == final.Number)]) &&
    Matches(await recovered.Pools.GetAsync(PilotRuntime.Pool, token), reserved: 1, queued: 0),
    "The replacement did not admit the final queued holder with a fresh ticket.");
var finalOutput = await ReleaseAndFinishAsync(recovered, ingress, finalRun, final, replacement.Pid, token);
Record("replacement-completed", new
{
    stoppedPid = survivor.Pid, replacementPid = replacement.Pid, secondHandoffMs,
    runs = new[] {
        new { runId = nextRun.Handle.RunId.Value, child = next.Child.Value, next.Ticket, output = nextOutput },
        new { runId = finalRun.Handle.RunId.Value, child = final.Child.Value, final.Ticket, output = finalOutput }
    }
});

Require(Matches(await recovered.Pools.GetAsync(PilotRuntime.Pool, token), reserved: 0, queued: 0),
    "A completed run left capacity or queued work behind.");
await foreach (var lease in recovered.Leases.EnumerateOutstandingAsync(token))
    throw new InvalidOperationException($"A completed run left an outstanding obligation: {lease.Status}.");

await replacement.StopAsync(token);
Record("drained", new { reserved = 0, queued = 0, outstanding = 0, elapsedMs = startedAt.Elapsed.TotalMilliseconds });
Console.WriteLine("PILOT PASS");

static StartIdempotencyKey Key(int number) => StartIdempotencyKey.Create($"pilot-{number}");

static async Task<Run> StartAsync(PilotRuntime runtime, int number, CancellationToken token)
{
    var start = await runtime.DagDefinition.StartOrGetAsync(number, Key(number), token);
    Require(start is DagStartResult.Accepted { WasExisting: false }, "A fresh run did not start.");
    return new Run(number, start.GetHandleOrThrow());
}

static Task<Held> ObserveHeldAsync(PilotRuntime runtime, IReadOnlyList<Run> runs, CancellationToken token) =>
    EventuallyAsync("one protected child waiting with an exact held ticket", async () =>
    {
        Held? observed = null;
        foreach (var run in runs)
        {
            var snapshot = await run.Handle.GetSnapshotAsync(token);
            Require(snapshot.Status == DagRunStatus.Running,
                $"Run {run.Number} terminated before its expected wait: {snapshot.Status}; " +
                string.Join(", ", snapshot.Nodes.Select(node => $"{node.NodeId.Value}={node.Status} {node.Failure?.Code}")));
            var node = snapshot.Nodes[0];
            if (node.Status != DagNodeStatus.Running || node.ChildInstanceId is not { } childId)
                continue;
            WorkflowInstanceHandle<PilotOutput> child;
            try
            {
                child = await runtime.WorkflowDefinition.GetInstanceAsync(childId, token);
            }
            catch (WorkflowInstanceNotFoundException)
            {
                // DAG admission can record the child ID before its start commits.
                continue;
            }
            if ((await child.GetSnapshotAsync(token)).ActiveWaits.SingleOrDefault() is not { } wait)
                continue;
            var state = await child.GetStateAsync<PilotState>(token);
            var lease = await runtime.Leases.GetAsync(LeaseProtectionToken.Parse(state.ProtectionToken), token);
            Require(state.Number == run.Number && state.EnteredPid != 0 && state.ResumedPid == 0 &&
                wait.EventContract.Equals(PilotRuntime.Release) && wait.CorrelationId.Equals(PilotRuntime.Correlation(run.Number)),
                "The child did not park at the expected protected wait.");
            Require(lease is { Status: DurableResourceLeaseObligationStatus.Held } &&
                lease.InstanceId.Equals(childId) &&
                lease.Tickets is [{ Units: 1 }], "The parked child did not preserve exactly one physical permit.");
            Require(observed is null, "Two children held the capacity-one pool at the same barrier.");
            var ticket = lease!.Tickets.Single();
            Require(ticket.Pool.Equals(PilotRuntime.Pool), "The parked child held the wrong pool.");
            observed = new Held(run.Number, childId, wait.WaitId.Value.ToString()!, lease.ProtectionToken.Value,
                ticket.TicketId, ticket.ProviderGeneration, state.EnteredPid);
        }
        return observed;
    }, token);

static async Task<PilotOutput> ReleaseAndFinishAsync(PilotRuntime runtime, IWorkflowEventIngress ingress,
    Run run, Held held, int expectedPid, CancellationToken token)
{
    Require(run.Number == held.Number, "The release targeted the wrong run.");
    var envelope = WorkflowInboundEvent<int>.Create(PilotRuntime.Release, EventId.Create($"release-{run.Number}"),
        PilotRuntime.Correlation(run.Number), null, DateTimeOffset.UtcNow,
        new WorkflowEventRoute.Direct(held.Child), run.Number);
    Require(await ingress.AcceptAsync(envelope, token) is WorkflowEventAcceptanceResult.Accepted &&
        await ingress.AcceptAsync(envelope, token) is WorkflowEventAcceptanceResult.Duplicate,
        "The protected event was not accepted and deduplicated.");
    var terminal = await EventuallyAsync($"terminal DAG {run.Number}", async () =>
    {
        var current = await run.Handle.GetSnapshotAsync(token);
        return current.Status == DagRunStatus.Running ? null : current;
    }, token);
    Require(terminal.Status == DagRunStatus.Succeeded && terminal.Nodes.Count == 2 &&
        terminal.Nodes.All(node => node.Status == DagNodeStatus.Succeeded && node.ChildInstanceId is not null) &&
        Equals(terminal.Nodes[0].ChildInstanceId, held.Child) &&
        !Equals(terminal.Nodes[0].ChildInstanceId, terminal.Nodes[1].ChildInstanceId),
        $"A run lost its original child or failed terminal progression: {terminal.Status}.");
    if (await run.Handle.GetOutputAsync(runtime.Dependent, token) is not DagNodeOutputResult<PilotOutput>.Available output)
        throw new InvalidOperationException("The dependent output is missing.");
    Require(output.Output == new PilotOutput(run.Number + 2, held.EnteredPid, expectedPid),
        "The output did not preserve its input, original worker, and actual resuming worker.");
    return output.Output;
}

static bool Matches(DurableResourcePoolSnapshot pool, int reserved, int queued) =>
    pool.ConfiguredCapacity == 1 && pool.ResizeDebt == 0 && pool.ReservedUnits == reserved &&
    pool.QueuedRequestCount == queued;

static async Task<T> EventuallyAsync<T>(string boundary, Func<Task<T?>> observe, CancellationToken token)
    where T : class
{
    try
    {
        while (true)
        {
            if (await observe() is { } result) return result;
            await Task.Delay(TimeSpan.FromMilliseconds(50), token);
        }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested)
    {
        throw new TimeoutException($"Pilot timed out awaiting {boundary}.");
    }
}

static void Record(string stage, object observations) =>
    Console.WriteLine("PILOT " + JsonSerializer.Serialize(new { stage, observations }));

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

internal sealed record Run(int Number, DagRunHandle Handle);
internal sealed record Held(int Number, InstanceId Child, string Wait, string ProtectionToken, string Ticket,
    long ProviderGeneration, int EnteredPid);
