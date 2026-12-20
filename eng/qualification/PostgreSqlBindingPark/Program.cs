using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using EventId = OrcaCore.EventId;

if (args[0] == "inspect-pe")
{
    var files = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(args[1]))!;
    var rows = files.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair =>
    {
        using var stream = File.OpenRead(pair.Value);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return new { Name = pair.Key, Sha256 = Proof.Hash(File.ReadAllBytes(pair.Value)),
            Mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToString() };
    }).ToArray();
    File.WriteAllText(args[2], JsonSerializer.Serialize(new { Pid = Environment.ProcessId, Assemblies = rows }));
    return;
}

var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(args[1]))!;
Proof.Require(args[0] == settings.Role && !File.Exists(args[2]), "fresh exact role receipt");
Proof.Settings = settings;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = deadline.Token;
var definition = Workflow.Durable<State>(DefinitionId.Parse("4ca670a2-fb1b-4d7c-900a-011199206001"), DefinitionVersion.Initial)
    .Init<int>(n => { Proof.Entry("init"); return new State(n, 0, 0); })
    .Then<Enter>()
    .Wait(Proof.Release, s => Proof.Correlation(s.Value.Number))
    .Then<Resume>()
    .End(s => { Proof.Entry("output"); return new Output(s.Value.Number, s.Value.EnteredPid, s.Value.ResumedPid); })
    .Build();

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
builder.Logging.ClearProviders();
builder.Services.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(
    Environment.GetEnvironmentVariable("ORCA_BINDING_CONNECTION") ?? throw new InvalidOperationException("No connection."), settings.Schema));
var engine = settings.Role is "seed" or "missing" or "compatible" or "drain" or "cold";
if (engine)
{
    if (settings.Role is "seed" or "drain") builder.Services.AddSingleton<IMessageDispatcher, LifecycleAcknowledgement>();
    builder.Services.AddTransient<Enter>();
    builder.Services.AddTransient<Resume>();
    var registration = builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
        ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("p06-binding"), Pools = [] }
    });
    if (settings.Role != "missing") registration.AddWorkflow(definition);
}
else if (settings.Role == "ingress") builder.Services.AddOrcaCoreEventReader(Proof.Release).AddOrcaCoreDurableEventIngress();
else Proof.Require(settings.Role == "preflight", "known role");

if (settings.Role is "missing" or "compatible")
{
    var original = builder.Services.Single(r => r.ServiceType == typeof(IWorkflowOutboxStore));
    Proof.Require(original.ImplementationFactory is not null && original.Lifetime == ServiceLifetime.Singleton, "public singleton outbox port factory");
    builder.Services.Replace(ServiceDescriptor.Singleton<IWorkflowOutboxStore>(services =>
        new ClaimBarrier((IWorkflowOutboxStore)original.ImplementationFactory!(services), settings)));
}

var host = builder.Build();
var started = false;
var stopped = false;
var disposed = false;
object? result = null;
try
{
    if (settings.Role == "missing")
    {
        try
        {
            host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
            throw new InvalidOperationException("Missing catalog unexpectedly bound the definition.");
        }
        catch (WorkflowDefinitionNotRegisteredException error)
        {
            Proof.Require(error.DefinitionId == definition.DefinitionId && error.DefinitionVersion == definition.DefinitionVersion &&
                error.DefinitionFingerprint == definition.DefinitionFingerprint, "exact missing reference");
            Proof.Emit("missing-reference", new { error.Code, error.DefinitionId, error.DefinitionVersion, error.DefinitionFingerprint });
        }
    }
    if (settings.Role == "seed")
    {
        // A separate preflight process already initialized the schema. Admission here
        // precedes background loops, so the seed reaches its business wait deterministically.
        var handle = (await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference)
            .StartOrGetAsync(settings.Input, StartIdempotencyKey.Create(settings.Nonce), token)).GetHandleOrThrow();
        result = new { InstanceId = handle.InstanceId.Value.ToString() };
        Proof.Emit("seed", result);
    }
    if (settings.Role == "ingress")
    {
        var accepted = await host.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(
            WorkflowInboundEvent<int>.Create(Proof.Release, EventId.Create(settings.EventId!), Proof.Correlation(settings.Input),
                null, DateTimeOffset.Parse(settings.OccurredAt!, System.Globalization.CultureInfo.InvariantCulture),
                new WorkflowEventRoute.Direct(InstanceId.Parse(settings.InstanceId!)), settings.Input), token);
        Proof.Require(accepted is WorkflowEventAcceptanceResult.Accepted, "actual typed ingress Accepted");
        result = new { Accepted = accepted.ToString() };
        Proof.Emit("accepted", result);
    }
    else if (settings.Role == "cold")
    {
        var handle = await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference)
            .GetInstanceAsync(InstanceId.Parse(settings.InstanceId!), token);
        result = await handle.WaitForOutputAsync(token);
        Proof.Emit("output", result);
    }
    else
    {
        await host.StartAsync(token);
        started = true;
        Proof.Emit("ready", new { Role = settings.Role });
        if (settings.Role != "preflight")
        {
            while (await Console.In.ReadLineAsync(token) is { } command && command != "stop")
            {
                if (settings.Role == "compatible" && command == "output")
                {
                    var handle = await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference)
                        .GetInstanceAsync(InstanceId.Parse(settings.InstanceId!), token);
                    result = await handle.WaitForOutputAsync(token);
                    Proof.Emit("output", result);
                }
                else throw new InvalidOperationException("Invalid controller command.");
            }
        }
    }
}
finally
{
    // Failure while the parent is inspecting a committed claim must still unblock
    // the actual provider call before stopping and joining hosted loops.
    if (settings.Gate is not null) File.WriteAllText(settings.Gate, "release");
    try
    {
        if (started)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await host.StopAsync(stop.Token);
            stopped = true;
        }
    }
    finally { host.Dispose(); disposed = true; }
}

var naturalAssemblies = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name!)
    .Where(name => name.StartsWith("OrcaCore", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
// Explicitly load the complete installed closure for identity measurement. This
// observation does not claim that every role naturally executed every library.
var assemblies = Proof.ProductAssemblies.Select(Assembly.Load).Select(a => new
{
    Name = a.GetName().Name!, Path = a.Location,
    Sha256 = Proof.Hash(File.ReadAllBytes(a.Location)), Mvid = a.ManifestModule.ModuleVersionId.ToString()
}).OrderBy(a => a.Name, StringComparer.Ordinal).ToArray();
File.WriteAllText(args[2], JsonSerializer.Serialize(new
{
    settings.Role, settings.Nonce, settings.Schema, settings.InstanceId, settings.EventId, settings.Input,
    Pid = Environment.ProcessId, StartedAt = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(),
    ManifestSha256 = Proof.Hash(File.ReadAllBytes(args[1])), Started = started, Stopped = stopped, Disposed = disposed,
    Result = result, Assemblies = assemblies, NaturalAssemblies = naturalAssemblies,
    Consumer = new { Path = Assembly.GetExecutingAssembly().Location,
        Sha256 = Proof.Hash(File.ReadAllBytes(Assembly.GetExecutingAssembly().Location)),
        Mvid = Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString() }
}));
Proof.Emit("joined", new { settings.Role });

internal sealed record Settings(string Role, string Nonce, string Schema, string Ledger, int Input = 41,
    string? InstanceId = null, string? EventId = null, string? OccurredAt = null, string? Gate = null, string? ContinueId = null);
internal sealed record State(int Number, int EnteredPid, int ResumedPid);
internal sealed record Output(int Number, int EnteredPid, int ResumedPid);

internal static class Proof
{
    internal static Settings Settings = null!;
    internal static readonly string[] ProductAssemblies = ["OrcaCore", "OrcaCore.Core", "OrcaCore.Durable.Hosting", "OrcaCore.Engine.Durable",
        "OrcaCore.Provider.Abstractions", "OrcaCore.Providers.PostgreSql", "OrcaCore.Runtime.Protocol"];
    internal static readonly WorkflowEventContract<int> Release = WorkflowEventContract<int>.Create(
        EventName.Create("p06.binding.release"), EventContractVersion.Initial);
    internal static CorrelationId Correlation(int n) => CorrelationId.Create($"binding-{n}");
    internal static readonly object Sync = new();
    internal static string Hash(byte[] raw) => Convert.ToHexStringLower(SHA256.HashData(raw));
    internal static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    internal static void Emit(string kind, object value)
    {
        lock (Sync) Console.WriteLine(JsonSerializer.Serialize(new { Kind = kind, Pid = Environment.ProcessId, Value = value }));
    }
    internal static void Entry(string phase)
    {
        lock (Sync) File.AppendAllText(Settings.Ledger, JsonSerializer.Serialize(new { Phase = phase, Pid = Environment.ProcessId, Settings.Nonce }) + "\n");
    }
}

internal sealed class Enter : IStep<State>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        Proof.Entry("enter");
        Proof.Require(context.State.EnteredPid == 0 && context.State.ResumedPid == 0, "single original enter");
        context.ReplaceState(context.State with { EnteredPid = Environment.ProcessId });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

internal sealed class Resume : IStep<State>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        Proof.Entry("resume");
        Proof.Require(context.State.EnteredPid != 0 && context.State.ResumedPid == 0 &&
            context.ResumedEvent?.GetPayload(Proof.Release) == context.State.Number, "single original matched typed resume");
        context.ReplaceState(context.State with { ResumedPid = Environment.ProcessId });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

internal sealed class LifecycleAcknowledgement : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token)
    {
        Proof.Require(record.Kind == "workflow-lifecycle-v1", "lifecycle-only dispatcher");
        return Task.FromResult(DispatchResult.Success);
    }
}

// Only the public provider port is decorated. The barrier follows the successful
// native claim; the returned records, payload, lease and attempt are unchanged.
internal sealed class ClaimBarrier(IWorkflowOutboxStore inner, Settings settings) : IWorkflowOutboxStore
{
    private int gated;
    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int max, CancellationToken token) => inner.ClaimAsync(max, token);
    public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
    {
        var rows = await inner.ClaimAsync(request, token);
        if (request.KindSelector?.Include is { Count: 1 } include && include.Contains(OutboxKinds.Continue) &&
            (settings.Role == "missing" || rows.Count != 0) &&
            Interlocked.CompareExchange(ref gated, 1, 0) == 0)
        {
            if (settings.Role == "missing")
            {
                Proof.Require(rows.Count == 0, "ineligible worker must not claim a continuation");
                Proof.Emit("skipped", new { settings.ContinueId, settings.InstanceId, Count = rows.Count });
                while (!File.Exists(settings.Gate!)) await Task.Delay(25, token);
                return rows;
            }
            Proof.Require(rows.Count == 1 && rows[0].OutboxRecordId.Value.ToString() == settings.ContinueId &&
                rows[0].Kind == OutboxKinds.Continue && rows[0].DispatchAttempt == 1, "exact first committed continue claim");
            var signal = DurableContinuationSignal.Deserialize(rows[0].Payload);
            Proof.Require(signal.InstanceId.Value.ToString() == settings.InstanceId && signal.NotBefore is null, "original continuation binding");
            Proof.Emit("claim", new { request.ClaimedAt, request.LeaseDuration, rows[0].DispatchAttempt, settings.ContinueId,
                InstanceId = signal.InstanceId.Value.ToString(), signal.OccurredAt, signal.NotBefore,
                PayloadSha256 = Proof.Hash(rows[0].Payload) });
            while (!File.Exists(settings.Gate!)) await Task.Delay(25, token);
        }
        return rows;
    }
    public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
    public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) => inner.GetDispatchSnapshotAsync(id, token);
    public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
    {
        var applied = await inner.MarkAsync(id, attempt, state, token);
        Proof.Emit("mark", new { Id = id.Value.ToString(), Attempt = attempt, State = state.ToString(), Applied = applied });
        return applied;
    }
    public async Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token)
    {
        var applied = await inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        Proof.Emit("mark-poisoned", new { Id = id.Value.ToString(), Attempt = attempt, Code = code, Applied = applied });
        return applied;
    }
    public async Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token)
    {
        var applied = await inner.ReleaseAsync(id, attempt, token);
        Proof.Emit("release", new { Id = id.Value.ToString(), Attempt = attempt, Applied = applied });
        return applied;
    }
}
