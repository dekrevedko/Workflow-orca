using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;

if (args[0] == "inspect-pe")
{
    var files = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(args[1]))!;
    var values = files.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair =>
    {
        using var stream = File.OpenRead(pair.Value);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return new { Name = pair.Key, Sha256 = Check.Hash(File.ReadAllBytes(pair.Value)),
            Mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToString() };
    }).ToArray();
    File.WriteAllText(args[2], JsonSerializer.Serialize(new { Pid = Environment.ProcessId, Assemblies = values }));
    return;
}

var manifest = Path.GetFullPath(args[0]);
var receiptPath = Path.GetFullPath(args[1]);
var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(manifest))!;
var consumerSha = Check.Hash(File.ReadAllBytes(System.Reflection.Assembly.GetExecutingAssembly().Location));
Check.That(settings.ConsumerSha256 == consumerSha, "actual consumer executable");
Check.That(!File.Exists(receiptPath) && settings.Phase is "seed" or "operate" or "cold", "fresh known phase");
var connection = Environment.GetEnvironmentVariable("ORCA_G06_CONNECTION") ?? throw new InvalidOperationException("connection missing");
Check.That(Check.Hash(System.Text.Encoding.UTF8.GetBytes(connection)) == settings.DatabaseRoute, "actual database route");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = deadline.Token;
var release = WorkflowEventContract.Create(EventName.Create("G06-release"), EventContractVersion.Initial);
var producer = Workflow.Durable<int>(DefinitionId.Parse("bc9949c8-4e6b-48bb-95a2-df04e32fd201"), DefinitionVersion.Initial)
    .Init<int>(value => value).Wait(release, state => CorrelationId.Create(settings.Nonce + "-" + state.Value))
    .End(state => state.Value + 1).Build();
var consumer = Workflow.Durable<int>(DefinitionId.Parse("bc9949c8-4e6b-48bb-95a2-df04e32fd202"), DefinitionVersion.Initial)
    .Init<int>(value => value).End(state => state.Value + 1).Build();
var services = new ServiceCollection();
if (settings.Provider == "PostgreSQL") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
else if (settings.Provider == "SQLServer") services.AddOrcaCoreSqlServerDurableProvider(new(connection, "dbo"));
else throw new InvalidOperationException("unknown provider");
// The signal-only wait does not declare a wire schema for ingress.
services.AddOrcaCoreEventReader(release);
services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
{
    StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
    ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("g06-" + settings.Nonce), Pools = [] }
}).AddWorkflow(producer).AddWorkflow(consumer);
services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });
var provider = services.BuildServiceProvider();
var running = new Stack<IHostedService>();
var started = false; var stopped = false; var disposed = false;
Exception? operationalError = null;
JourneyProof result;
try
{
    foreach (var service in provider.GetServices<IHostedService>())
    {
        running.Push(service);
        await service.StartAsync(token);
    }
    started = true;
    var graph = Dag.Define<int>(DefinitionId.Parse("bc9949c8-4e6b-48bb-95a2-df04e32fd203"), DefinitionVersion.Initial);
    var produce = graph.Node(DagNodeId.Create("produce"), producer.Reference).MapInput(context => context.RunInput);
    var consume = graph.Node(DagNodeId.Create("consume"), consumer.Reference).DependsOn(produce)
        .MapInput(context => context.OutputOf(produce));
    var definition = provider.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
    var workflows = provider.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(producer.Reference);

    async Task<WorkflowInstanceSnapshot> ParkedAsync(DagRunHandle run, int input)
    {
        while (true)
        {
            var snapshot = await run.GetSnapshotAsync(token);
            Check.That(snapshot.Status == DagRunStatus.Running, "seed/cold parked parent running");
            Check.That(snapshot.Nodes[1].Status == DagNodeStatus.Pending && snapshot.Nodes[1].ChildInstanceId is null, "dependent has not started");
            if (snapshot.Nodes[0].ChildInstanceId is { } child)
            {
                try
                {
                var handle = await workflows.GetInstanceAsync(child, token);
                var state = await handle.GetSnapshotAsync(token);
                if (state.Status == WorkflowInstanceStatus.Waiting)
                {
                    Check.That(state.InstanceId.Equals(child) && state.DefinitionId.Equals(workflows.DefinitionId) &&
                        state.DefinitionVersion.Equals(workflows.DefinitionVersion) &&
                        state.DefinitionFingerprint.Equals(workflows.DefinitionFingerprint), "child workflow binding");
                    Check.That(state.ActiveWaits.Count == 1 && release.Equals(state.ActiveWaits[0].EventContract) &&
                        CorrelationId.Create(settings.Nonce + "-" + input).Equals(state.ActiveWaits[0].CorrelationId), "exact parked event wait");
                    return state;
                }
                }
                catch (WorkflowInstanceNotFoundException missing) when (settings.Phase == "seed" && missing.InstanceId.Equals(child))
                {
                    // Authorization precedes durable child creation; only initial seed may await that gap.
                }
            }
            await Task.Delay(25, token);
        }
    }

    async Task<RunProof> SeedAsync(int input, string suffix)
    {
        var key = StartIdempotencyKey.Create("g06-" + settings.Nonce + "-" + suffix);
        var start = await definition.StartOrGetAsync(input, key, token);
        Check.That(start is DagStartResult.Accepted { WasExisting: false }, "new run accepted");
        var run = start.GetHandleOrThrow();
        var child = await ParkedAsync(run, input);
        return new(run.RunId.ToString(), key.Value, input, Check.Json(await run.GetSnapshotAsync(token)),
            Check.Json(child), child.InstanceId.ToString(), Check.Json(child.ActiveWaits[0]));
    }

    async Task<DagRunHandle> ReopenParkedAsync(RunProof saved)
    {
        var run = await definition.GetRunAsync(DagRunId.Parse(saved.RunId), token);
        var child = await ParkedAsync(run, saved.Input);
        Check.That(Check.Json(await run.GetSnapshotAsync(token)) == saved.Parent && Check.Json(child) == saved.Child &&
            child.InstanceId.ToString() == saved.ChildId && Check.Json(child.ActiveWaits.Single()) == saved.Wait, "cold parked identity/snapshot/wait");
        return run;
    }

    async Task<ClosedProof> ClosedAsync(DagRunHandle run, RunProof seed, bool success)
    {
        var end = await run.WaitForTerminalAsync(token);
        Check.That(end.RunId.ToString() == seed.RunId && end.Status == (success ? DagRunStatus.Succeeded : DagRunStatus.Cancelled), "expected terminal parent");
        var first = await run.GetOutputAsync(produce, token);
        var second = await run.GetOutputAsync(consume, token);
        if (success)
            Check.That(first is DagNodeOutputResult<int>.Available { Output: 41 } &&
                second is DagNodeOutputResult<int>.Available { Output: 42 } &&
                end.Nodes.All(n => n.Status == DagNodeStatus.Succeeded), "typed dependency outputs 41/42");
        else
            Check.That(first is DagNodeOutputResult<int>.Unavailable a && a.Status == DagNodeStatus.Cancelled && Check.Json(a.Failure) == Check.Json(end.Nodes[0].Failure) &&
                second is DagNodeOutputResult<int>.Unavailable b && b.Status == DagNodeStatus.Cancelled && Check.Json(b.Failure) == Check.Json(end.Nodes[1].Failure) &&
                end.Nodes.All(n => n.Status == DagNodeStatus.Cancelled) && end.Nodes[1].ChildInstanceId is null, "typed cancellation without dependent admission");
        Check.That(end.Nodes[0].ChildInstanceId?.ToString() == seed.ChildId, "original producer child identity");
        var childHandle = await workflows.GetInstanceAsync(InstanceId.Parse(seed.ChildId), token);
        WorkflowInstanceSnapshot child;
        do { child = await childHandle.GetSnapshotAsync(token); if (child.Status is not (WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Cancelled)) await Task.Delay(25, token); }
        while (child.Status is not (WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Cancelled));
        Check.That(child.Status == (success ? WorkflowInstanceStatus.Completed : WorkflowInstanceStatus.Cancelled) && child.ActiveWaits.Count == 0, "terminal producer child");
        return new(Check.Json(end), Check.Json(child), Check.Json(first), Check.Json(second));
    }

    if (settings.Phase == "seed")
    {
        var a = await SeedAsync(40, "success"); var b = await SeedAsync(50, "cancel");
        Check.That(a.RunId != b.RunId && a.ChildId != b.ChildId && a.Wait != b.Wait, "distinct runs/children/waits");
        result = new(a, b, null, null, null, null, null, null);
    }
    else
    {
        var seed = settings.Seed ?? throw new InvalidOperationException("seed proof missing");
        if (settings.Phase == "operate")
        {
            var a = await ReopenParkedAsync(seed.Success); var b = await ReopenParkedAsync(seed.Cancel);
            var key = StartIdempotencyKey.Create(seed.Success.Key);
            var replay = await definition.StartOrGetAsync(40, key, token);
            Check.That(replay is DagStartResult.Accepted { WasExisting: true } && replay.GetHandleOrThrow().RunId.Equals(a.RunId), "exact replay returns winner");
            var changed = await definition.StartOrGetAsync(99, key, token);
            Check.That(changed is DagStartResult.Conflict, "divergent typed input conflict");
            var conflict = ((DagStartResult.Conflict)changed).Error;
            Check.That(conflict.Key.Equals(key) && conflict.ExistingDefinitionId.Equals(definition.DefinitionId) && conflict.AttemptedDefinitionId.Equals(definition.DefinitionId) &&
                conflict.ExistingDefinitionVersion.Equals(definition.DefinitionVersion) && conflict.AttemptedDefinitionVersion.Equals(definition.DefinitionVersion) &&
                conflict.ExistingDefinitionFingerprint.Equals(definition.DefinitionFingerprint) && conflict.AttemptedDefinitionFingerprint.Equals(definition.DefinitionFingerprint) &&
                conflict.ExistingInputFingerprint.Value == Check.Hash(JsonSerializer.SerializeToUtf8Bytes(40)).ToUpperInvariant() &&
                conflict.AttemptedInputFingerprint.Value == Check.Hash(JsonSerializer.SerializeToUtf8Bytes(99)).ToUpperInvariant(), "exact conflict coordinates/fingerprints");
            var child = await ParkedAsync(a, 40); var wait = child.ActiveWaits.Single();
            var inbound = WorkflowInboundEvent.Create(
                release, EventId.Create(Guid.NewGuid().ToString("D")),
                wait.CorrelationId ?? throw new InvalidOperationException("Parked G06 release requires a correlation ID."),
                null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(child.InstanceId));
            var accepted = await provider.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token);
            Check.That(accepted is WorkflowEventAcceptanceResult.Accepted, "public direct ingress accepted");
            var success = await ClosedAsync(a, seed.Success, true);
            await ParkedAsync(b, 50);
            var cancel = await b.RequestCancellationAsync(token);
            Check.That(cancel == DagCancellationRequestStatus.Requested, "first cancellation requested");
            var cancelled = await ClosedAsync(b, seed.Cancel, false);
            result = seed with
            {
                SuccessClosed = success, CancelClosed = cancelled, Conflict = Check.Json(conflict),
                Acceptance = Check.Json(new { Variant = accepted.GetType().Name, inbound.EventId, Route = inbound.Route.GetType().Name,
                    InstanceId = ((WorkflowEventRoute.Direct)inbound.Route).InstanceId, wait.WaitId, wait.EventContract, wait.CorrelationId }),
                Replay = Check.Json(new { ((DagStartResult.Accepted)replay).WasExisting, replay.GetHandleOrThrow().RunId }),
                Cancellation = cancel.ToString()
            };
        }
        else
        {
            var closed = settings.Closed ?? throw new InvalidOperationException("closed proof missing");
            var a = await definition.GetRunAsync(DagRunId.Parse(seed.Success.RunId), token);
            var b = await definition.GetRunAsync(DagRunId.Parse(seed.Cancel.RunId), token);
            var success = await ClosedAsync(a, seed.Success, true); var cancelled = await ClosedAsync(b, seed.Cancel, false);
            Check.That(success == closed.SuccessClosed && cancelled == closed.CancelClosed, "cold full closed snapshots/typed outputs");
            result = closed with { SuccessClosed = success, CancelClosed = cancelled };
        }
    }
}
catch (Exception error) { operationalError = error; throw; }
finally
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var cleanupErrors = new List<Exception>();
    while (running.TryPop(out var service))
        try { await service.StopAsync(stop.Token); } catch (Exception error) { cleanupErrors.Add(error); }
    stopped = cleanupErrors.Count == 0;
    try { await provider.DisposeAsync(); disposed = true; } catch (Exception error) { cleanupErrors.Add(error); }
    if (cleanupErrors.Count > 0)
    {
        if (operationalError is null) throw new AggregateException("G06 host cleanup failed", cleanupErrors);
        Console.Error.WriteLine(new AggregateException("G06 cleanup also failed", cleanupErrors));
    }
}
var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name!.StartsWith("OrcaCore", StringComparison.Ordinal))
    .Select(a => new { Name = a.GetName().Name!, Path = a.Location, Sha256 = Check.Hash(File.ReadAllBytes(a.Location)),
        Mvid = a.ManifestModule.ModuleVersionId.ToString() }).OrderBy(a => a.Name, StringComparer.Ordinal).ToArray();
File.WriteAllText(receiptPath, JsonSerializer.Serialize(new
{
    SchemaVersion = 1, settings.Phase, settings.Provider, settings.Nonce, settings.DatabaseRoute,
    settings.PriorReceiptSha256, ManifestSha256 = Check.Hash(File.ReadAllBytes(manifest)), Pid = Environment.ProcessId,
    ConsumerSha256 = Check.Hash(File.ReadAllBytes(System.Reflection.Assembly.GetExecutingAssembly().Location)),
    HostStarted = started, HostStopped = stopped, HostDisposed = disposed, Result = result, Assemblies = assemblies
}, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"G06 {settings.Provider} {settings.Phase} passed in PID {Environment.ProcessId}.");

public sealed record Settings(string Phase, string Provider, string Nonce, string DatabaseRoute, string ConsumerSha256,
    string? PriorReceiptSha256 = null, JourneyProof? Seed = null, JourneyProof? Closed = null);
public sealed record RunProof(string RunId, string Key, int Input, string Parent, string Child, string ChildId, string Wait);
public sealed record ClosedProof(string Parent, string Child, string FirstOutput, string SecondOutput);
public sealed record JourneyProof(RunProof Success, RunProof Cancel, ClosedProof? SuccessClosed, ClosedProof? CancelClosed,
    string? Conflict, string? Acceptance, string? Replay, string? Cancellation);
internal static class Check
{
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static string Json<T>(T value) => JsonSerializer.Serialize(value, value?.GetType() ?? typeof(T));
    internal static void That(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
