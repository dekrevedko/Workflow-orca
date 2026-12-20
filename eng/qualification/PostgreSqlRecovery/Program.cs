using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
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
Proof.Require(args[0] == settings.Role && !File.Exists(args[2]), "fresh exact recovery role");
Proof.Settings = settings;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
var token = deadline.Token;
var resource = Workflow.Durable<State>(DefinitionId.Parse("4ca670a2-fb1b-4d7c-900a-011199207001"), DefinitionVersion.Initial)
    .Init<int>(n => { Proof.Entry("init", n); return new State(n, 0, 0, ""); })
    .CompleteWithin(TimeSpan.FromMinutes(30))
    .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Proof.Pool)), lease => lease
        .Then<Enter>().Wait(Proof.Release, s => Proof.Correlation(s.Value.Number)).Then<Resume>())
    .End(s => { Proof.Entry("output", s.Value.Number); return new Output(s.Value.Number, s.Value.EnteredPid, s.Value.ResumedPid, s.Value.Token); })
    .Build();
var publication = Workflow.Durable<int>(DefinitionId.Parse("4ca670a2-fb1b-4d7c-900a-011199207002"), DefinitionVersion.Initial)
    .Init<int>(n => { Proof.Entry("publication-init", n); return n; })
    .Publish(Proof.Published, s => Proof.Correlation(s.Value), s => s.Value)
    .End(s => { Proof.Entry("publication-output", s.Value); return s.Value; })
    .Build();

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
builder.Logging.ClearProviders();
builder.Services.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(
    Environment.GetEnvironmentVariable("ORCA_BINDING_CONNECTION") ?? throw new InvalidOperationException("No workflow connection."), settings.Schema));
var sink = new EffectSink(Environment.GetEnvironmentVariable("ORCA_RECOVERY_SINK") ?? throw new InvalidOperationException("No sink connection."));
builder.Services.AddSingleton<IWorkflowEventDispatcher>(sink);
if (settings.Role is "seed" or "compatible" or "cold")
{
    builder.Services.AddSingleton<IMessageDispatcher, LifecycleAcknowledgement>();
    builder.Services.AddOrcaCoreEventWriter(Proof.Published);
    builder.Services.AddTransient<Enter>(); builder.Services.AddTransient<Resume>();
    builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
        ResourcePools = new()
        {
            PartitionId = ResourceGovernancePartitionId.Create("p07-recovery"),
            Pools = [DurableResourcePoolDefinition.Create(Proof.Pool, 1, TimeSpan.FromHours(1))]
        }
    }).AddWorkflow(resource).AddWorkflow(publication);
}
else if (settings.Role == "ingress") builder.Services.AddOrcaCoreEventReader(Proof.Release).AddOrcaCoreDurableEventIngress();
else Proof.Require(settings.Role is "preflight" or "probe", "known recovery role");

var host = builder.Build(); var started = false; var stopped = false; var disposed = false; object? result = null;
try
{
    if (settings.Role == "seed")
    {
        var pool = await host.Services.GetRequiredService<IDurableResourcePoolManagement>().GetAsync(Proof.Pool, token);
        Proof.Require(pool.ConfiguredCapacity == 1, "capacity-one pool initialized before admission");
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(resource.Reference);
        var a = (await handle.StartOrGetAsync(41, StartIdempotencyKey.Create("p07-a"), token)).GetHandleOrThrow();
        Proof.Emit("seed-a", new { InstanceId = a.InstanceId.Value.ToString() });
        var b = (await handle.StartOrGetAsync(42, StartIdempotencyKey.Create("p07-b"), token)).GetHandleOrThrow();
        var c = (await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(publication.Reference)
            .StartOrGetAsync(43, StartIdempotencyKey.Create("p07-c"), token)).GetHandleOrThrow();
        result = new { A = a.InstanceId.Value.ToString(), B = b.InstanceId.Value.ToString(), C = c.InstanceId.Value.ToString(),
            ResourceDefinition = resource.DefinitionId, ResourceVersion = resource.DefinitionVersion, ResourceFingerprint = resource.DefinitionFingerprint,
            PublicationDefinition = publication.DefinitionId, PublicationVersion = publication.DefinitionVersion, PublicationFingerprint = publication.DefinitionFingerprint };
        Proof.Emit("seed", result);
    }
    if (settings.Role == "ingress")
    {
        var envelope = WorkflowInboundEvent<int>.Create(Proof.Release, EventId.Create(settings.EventId!), Proof.Correlation(settings.Input),
            null, DateTimeOffset.Parse(settings.OccurredAt!, System.Globalization.CultureInfo.InvariantCulture),
            new WorkflowEventRoute.Direct(InstanceId.Parse(settings.InstanceId!)), settings.Input);
        var ingress = host.Services.GetRequiredService<IWorkflowEventIngress>(); var acceptances = new List<string>();
        for (var i = 0; i < settings.Sends; i++)
        {
            var acceptance = await ingress.AcceptAsync(envelope, token);
            var name = acceptance switch
            {
                WorkflowEventAcceptanceResult.Accepted => "Accepted",
                WorkflowEventAcceptanceResult.Duplicate => "Duplicate",
                _ => throw new InvalidOperationException("Unexpected recovery acceptance " + acceptance)
            };
            acceptances.Add(name);
        }
        result = acceptances; Proof.Emit("accepted", result);
    }
    else if (settings.Role == "probe")
    {
        var status = await sink.ApplyAsync(settings.EventId!, settings.InstanceId!, Proof.Correlation(43).Value, -999, token);
        Proof.Require(status == "Mismatch", "actual sink rejects changed content for original event");
        result = status; Proof.Emit("probe", status);
    }
    else if (settings.Role == "cold")
    {
        result = settings.Input == 43
            ? await (await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(publication.Reference)
                .GetInstanceAsync(InstanceId.Parse(settings.InstanceId!), token)).WaitForOutputAsync(token)
            : await (await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(resource.Reference)
                .GetInstanceAsync(InstanceId.Parse(settings.InstanceId!), token)).WaitForOutputAsync(token);
        Proof.Emit("output", result);
    }
    else
    {
        await host.StartAsync(token); started = true; Proof.Emit("ready", new { settings.Role });
        if (settings.Role != "preflight")
        {
            while (await Console.In.ReadLineAsync(token) is { } command && command != "stop")
            {
                if (!command.StartsWith("output ", StringComparison.Ordinal)) throw new InvalidOperationException("Unknown recovery command.");
                var parts = command[7..].Split(':');
                result = parts[0] == "43"
                    ? await (await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(publication.Reference)
                        .GetInstanceAsync(InstanceId.Parse(parts[1]), token)).WaitForOutputAsync(token)
                    : await (await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(resource.Reference)
                        .GetInstanceAsync(InstanceId.Parse(parts[1]), token)).WaitForOutputAsync(token);
                Proof.Emit("output-"+parts[0], result);
            }
        }
    }
}
finally
{
    try
    {
        if (settings.GateFolder is not null)
            foreach (var gate in new[] { "enter-41", "resume-41", "enter-42", "resume-42" }) File.WriteAllText(Path.Combine(settings.GateFolder, gate+".release"), "release");
    }
    finally
    {
        try
        {
            if (started)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await host.StopAsync(stop.Token); stopped = true;
            }
        }
        finally { host.Dispose(); disposed = true; }
    }
}
var natural = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name!).Where(n => n.StartsWith("OrcaCore", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
var assemblies = Proof.Products.Select(Assembly.Load).Select(a => new
{
    Name = a.GetName().Name!, Path = a.Location, Sha256 = Proof.Hash(File.ReadAllBytes(a.Location)), Mvid = a.ManifestModule.ModuleVersionId.ToString()
}).OrderBy(a => a.Name, StringComparer.Ordinal).ToArray();
var assembly = Assembly.GetExecutingAssembly();
File.WriteAllText(args[2], JsonSerializer.Serialize(new
{
    settings.Role, settings.Nonce, settings.Schema, settings.InstanceId, settings.EventId, settings.Input,
    Pid = Environment.ProcessId, StartedAt = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(),
    ManifestSha256 = Proof.Hash(File.ReadAllBytes(args[1])), Started = started, Stopped = stopped, Disposed = disposed,
    Result = result, Assemblies = assemblies, NaturalAssemblies = natural,
    Consumer = new { Path = assembly.Location, Sha256 = Proof.Hash(File.ReadAllBytes(assembly.Location)), Mvid = assembly.ManifestModule.ModuleVersionId.ToString() }
}));
Proof.Emit("joined", new { settings.Role });

internal sealed record Settings(string Role, string Nonce, string Schema, string Ledger, int Input = 41,
    string? InstanceId = null, string? EventId = null, string? OccurredAt = null, string? GateFolder = null, int Sends = 1);
internal sealed record State(int Number, int EnteredPid, int ResumedPid, string Token);
internal sealed record Output(int Number, int EnteredPid, int ResumedPid, string Token);
internal static class Proof
{
    internal static Settings Settings = null!;
    internal static readonly object Sync = new();
    internal static readonly string[] Products = ["OrcaCore", "OrcaCore.Core", "OrcaCore.Durable.Hosting", "OrcaCore.Engine.Durable",
        "OrcaCore.Provider.Abstractions", "OrcaCore.Providers.PostgreSql", "OrcaCore.Runtime.Protocol"];
    internal static readonly ResourcePoolName Pool = ResourcePoolName.Create("p07-capacity-one");
    internal static readonly WorkflowEventContract<int> Release = WorkflowEventContract<int>.Create(EventName.Create("p07.release"), EventContractVersion.Initial);
    internal static readonly WorkflowEventContract<int> Published = WorkflowEventContract<int>.Create(EventName.Create("p07.effect"), EventContractVersion.Initial);
    internal static CorrelationId Correlation(int n) => CorrelationId.Create($"p07-{n}");
    internal static string Hash(byte[] raw) => Convert.ToHexStringLower(SHA256.HashData(raw));
    internal static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    internal static void Emit(string kind, object value) { lock (Sync) Console.WriteLine(JsonSerializer.Serialize(new { Kind = kind, Pid = Environment.ProcessId, Value = value })); }
    internal static void Entry(string phase, int number, object? details = null)
    {
        lock (Sync) File.AppendAllText(Settings.Ledger, JsonSerializer.Serialize(new { Phase = phase, Number = number,
            Pid = Environment.ProcessId, Settings.Nonce, At = DateTimeOffset.UtcNow, Details = details })+"\n");
    }
    internal static async Task PhysicalAsync(string phase, StepContext<State> context, IDurableResourceLeaseDiagnostics diagnostics, CancellationToken token)
    {
        var number = context.State.Number;
        var invocation = new { InstanceId = context.Execution.WorkflowInstanceId.Value.ToString(),
            OperationId = context.Execution.OperationId.ToString(), context.Execution.AttemptNumber,
            Token = context.ResourceLease?.ProtectionToken.Value };
        Entry(phase, number, invocation); // Count the call before any awaited proof or assertion.
        Require(context.ResourceLease is not null && context.Execution.AttemptNumber == 1, "real protected attempt");
        var obligation = await diagnostics.GetAsync(context.ResourceLease!.ProtectionToken, token);
        Require(obligation is not null && obligation.Status == DurableResourceLeaseObligationStatus.Held &&
            obligation.InstanceId.Equals(context.Execution.WorkflowInstanceId) && obligation.Tickets.Count == 1, "exact held public diagnostic");
        Emit(phase+"-"+number, new { Number = number, Invocation = invocation, Diagnostic = obligation });
        var release = Path.Combine(Settings.GateFolder!, phase+"-"+number+".release");
        while (!File.Exists(release)) await Task.Delay(25, token);
    }
}
internal sealed class Enter(IDurableResourceLeaseDiagnostics diagnostics) : IStep<State>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        await Proof.PhysicalAsync("enter", context, diagnostics, token);
        Proof.Require(context.State.EnteredPid == 0, "single protected Enter");
        context.ReplaceState(context.State with { EnteredPid = Environment.ProcessId, Token = context.ResourceLease!.ProtectionToken.Value });
        return new StepResult.Completed();
    }
}
internal sealed class Resume(IDurableResourceLeaseDiagnostics diagnostics) : IStep<State>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        await Proof.PhysicalAsync("resume", context, diagnostics, token);
        Proof.Require(context.State.ResumedPid == 0 && context.State.Token == context.ResourceLease!.ProtectionToken.Value &&
            context.ResumedEvent?.GetPayload(Proof.Release) == context.State.Number, "original exact typed resume and protection token");
        context.ReplaceState(context.State with { ResumedPid = Environment.ProcessId });
        return new StepResult.Completed();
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
internal sealed class EffectSink(string connection) : IWorkflowEventDispatcher
{
    public async ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent envelope, CancellationToken token)
    {
        Proof.Require(envelope.CorrelationId.Equals(Proof.Correlation(43)), "original effect correlation");
        var decision = await ApplyAsync(envelope.EventId.Value, envelope.OriginInstanceId.Value.ToString(), envelope.CorrelationId.Value,
            envelope.GetPayload(Proof.Published), token);
        return decision switch
        {
            "Mismatch" => new WorkflowEventDispatchResult.PermanentFailure(WorkflowEventDispatchFailure.Create("P07_EFFECT_MISMATCH")),
            "Retry" => new WorkflowEventDispatchResult.RetryableFailure(WorkflowEventDispatchFailure.Create("P07_ACK_WITHHELD")),
            "Ack" => new WorkflowEventDispatchResult.Succeeded(),
            _ => throw new InvalidOperationException("Unknown sink decision.")
        };
    }
    internal async Task<string> ApplyAsync(string id, string origin, string correlation, int value, CancellationToken token)
    {
        await using var data = new NpgsqlConnection(connection); await data.OpenAsync(token);
        await using var tx = await data.BeginTransactionAsync(token);
        await using var insert = new NpgsqlCommand("insert into effects(event_id,origin,correlation,value) values(@id,@origin,@correlation,@value) on conflict(event_id) do nothing", data, tx);
        insert.Parameters.AddWithValue("id",id); insert.Parameters.AddWithValue("origin",origin);
        insert.Parameters.AddWithValue("correlation",correlation); insert.Parameters.AddWithValue("value",value);
        await insert.ExecuteNonQueryAsync(token);
        await using var inspect = new NpgsqlCommand("select origin=@origin and correlation=@correlation and value=@value from effects where event_id=@id for update", data, tx);
        inspect.Parameters.AddWithValue("id",id); inspect.Parameters.AddWithValue("origin",origin);
        inspect.Parameters.AddWithValue("correlation",correlation); inspect.Parameters.AddWithValue("value",value);
        var matches = (bool)(await inspect.ExecuteScalarAsync(token))!;
        await using var attempt = new NpgsqlCommand("insert into attempts(event_id,origin,correlation,value,pid,nonce,accepted) values(@id,@origin,@correlation,@value,@pid,@nonce,@accepted)", data, tx);
        attempt.Parameters.AddWithValue("id",id); attempt.Parameters.AddWithValue("origin",origin);
        attempt.Parameters.AddWithValue("correlation",correlation); attempt.Parameters.AddWithValue("value",value);
        attempt.Parameters.AddWithValue("pid",Environment.ProcessId); attempt.Parameters.AddWithValue("nonce",Proof.Settings.Nonce); attempt.Parameters.AddWithValue("accepted",matches);
        await attempt.ExecuteNonQueryAsync(token);
        await using var gate = new NpgsqlCommand("select allow_ack from ack_gate",data,tx);
        var allowed = (bool)(await gate.ExecuteScalarAsync(token))!;
        await tx.CommitAsync(token);
        return matches ? allowed ? "Ack" : "Retry" : "Mismatch";
    }
}
