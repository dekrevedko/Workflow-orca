using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using EventId = OrcaCore.EventId;
using OrcaCore;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;

var role = args[0];
var provider = args[1];
var manifestPath = Path.GetFullPath(args[2]);
var outputPath = Path.GetFullPath(args[3]);
var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(manifestPath))!;
var connection = Environment.GetEnvironmentVariable("ORCACORE_D07_CONNECTION") ?? throw new InvalidOperationException("Connection required");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
var token = deadline.Token;
var recorder = new Recorder(settings);
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == OrcaCoreDiagnostics.DurableSourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded
};
ActivitySource.AddActivityListener(listener);
var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
ConfigureProvider(builder.Services);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(recorder);
var definition = Recipe.Create();
if (role == "ingress")
{
    builder.Services.AddOrcaCoreEventReader(Contracts.Inbound);
    builder.Services.AddOrcaCoreDurableEventIngress();
}
else
{
    builder.Services.AddOrcaCoreEventWriter(Contracts.Outbound);
    builder.Services.AddTransient<Consume>();
    builder.Services.AddSingleton<IWorkflowEventDispatcher>(recorder);
    if (role == "recover") builder.Services.AddSingleton<IMessageDispatcher>(recorder);
    builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
    {
        StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
        ResourcePools = new DurableResourcePoolOptions { PartitionId = ResourceGovernancePartitionId.Create("d07"), Pools = [] }
    }).AddWorkflow(definition);
}
var host = builder.Build();
object result;
try
{
    await host.StartAsync(token);
    var services = host.Services;
    var store = services.GetRequiredService<IWorkflowEventStore>();
    var inbox = services.GetRequiredService<IWorkflowInboxStore>();
    var keys = services.GetRequiredService<IWorkflowStartIdempotencyStore>();
    if (role == "seed")
    {
        Checks.That(services.GetService<IMessageDispatcher>() is null, "seed has no internal discard/dispatcher");
        var registered = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var instance = (await registered.StartOrGetAsync(new SeedInput(7, settings.Correlation), StartIdempotencyKey.Create(settings.RunId), token)).GetHandleOrThrow();
        await Checks.Until(async () =>
        {
            var projection = await services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(instance.InstanceId, token);
            return projection.HasValue && projection.Value.ActiveWaits.Count == 1;
        }, token);
        Checks.That((await instance.GetSnapshotAsync(token)).Status == WorkflowInstanceStatus.Waiting, "seed is actually waiting");
        Checks.That(recorder.BodyCalls == 0 && recorder.Public.Count == 0 && recorder.Internal.Count == 0, "no consuming body or outgoing delivery before ingress");
        var binding = (await keys.GetStartedAsync(settings.RunId, token)).Value;
        var checkpoint = (await store.LoadCheckpointAsync(instance.InstanceId, token)).Value;
        result = new { InstanceId = instance.InstanceId.ToString(), binding.DefinitionFingerprint, CheckpointVersion = checkpoint.StreamVersion.Value, CheckpointSha256 = Checks.Hash(checkpoint.Payload), BodyCalls = 0 };
    }
    else if (role == "ingress")
    {
        Checks.That(services.GetService<IWorkflowDefinitionRegistry>() is null, "ingress-only role has no definition catalog");
        Checks.That(services.GetService<IMessageDispatcher>() is null, "ingress has no internal dispatcher");
        var id = InstanceId.Parse(settings.InstanceId!);
        var inbound = WorkflowInboundEvent<Approval>.Create(Contracts.Inbound, EventId.Create(settings.EventId),
            CorrelationId.Create(settings.Correlation), EventId.Create(settings.Cause), settings.OccurredAt,
            new WorkflowEventRoute.Direct(id), new Approval(42));
        var acceptance = await services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token);
        Checks.That(acceptance is WorkflowEventAcceptanceResult.Accepted, "actual public callback accepted E");
        var accepted = (await inbox.GetAsync(id, EventId.Create(settings.EventId), token)).Value;
        Checks.That(accepted.State is InboxRecordState.Received or InboxRecordState.Applied, "accepted work survives ingress-only exit");
        Checks.That(accepted.Envelope!.CausationEventId!.Equals(EventId.Create(settings.Cause)) && accepted.Envelope.OccurredAt.EqualsExact(settings.OccurredAt), "original accepted cause/time persist");
        result = new { InstanceId = id.ToString(), State = accepted.State.ToString(), acceptance = acceptance.GetType().Name, HasDefinitionCatalog = false };
    }
    else if (role == "recover")
    {
        var id = InstanceId.Parse(settings.InstanceId!);
        var registered = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var instance = await registered.GetInstanceAsync(id, token);
        var output = await instance.WaitForOutputAsync(token);
        Checks.That(output.Value == 49 && output.Attempt == 1 && !string.IsNullOrWhiteSpace(output.OperationId), "typed output contains actual first admitted operation");
        await Checks.Until(() => Task.FromResult(recorder.Public.Count > 0 && recorder.Internal.Values.Any(row => Recorder.Name(row) == "InstanceCompleted")), token);
        var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        var sourceIds = history.Where(fact => fact is WorkflowStartedEvent or WorkflowWaitRegisteredEvent or WorkflowTimerScheduledEvent or
            WorkflowWaitMatchedEvent or WorkflowTimerFiredEvent or WorkflowStepCompletedEvent or WorkflowStepFailedEvent or WorkflowCompletedEvent)
            .Select(fact => fact.EventId.Value).ToHashSet(StringComparer.Ordinal);
        await Checks.Until(() => Task.FromResult(recorder.Internal.Count >= sourceIds.Count), token);
        var delivered = recorder.Internal.Values.ToArray();
        var observedSources = delivered.Select(row =>
        {
            using var json = JsonDocument.Parse(row.Payload);
            var value = json.RootElement;
            Checks.That(row.Kind == "workflow-lifecycle-v1" && value.GetProperty("version").GetInt32() == 1, "actual private lifecycle framing");
            Checks.That(value.GetProperty("publicationId").GetString() == row.OutboxRecordId.ToString(), "committed lifecycle row identity");
            var source = value.GetProperty("sourceEventId").GetString()!;
            var index = history.Select(fact => fact.EventId.Value).ToList().IndexOf(source);
            Checks.That(index >= 0 && value.GetProperty("sourceStreamVersion").GetInt64() == index + 1, "actual committed lifecycle fact position");
            Checks.That(value.GetProperty("instanceId").GetString() == id.ToString() && value.GetProperty("definitionId").GetString() == definition.DefinitionId.ToString() && value.GetProperty("definitionVersion").GetInt32() == definition.DefinitionVersion.Value, "actual lifecycle definition binding");
            return source;
        }).ToArray();
        Checks.That(observedSources.Length == observedSources.Distinct(StringComparer.Ordinal).Count() && sourceIds.SetEquals(observedSources), "installed lifecycle source/publication bijection");
        Checks.That(delivered.Count(row => Recorder.Name(row) == "InstanceCompleted") == 1, "one completion despite two terminal facts");
        var matched = history.OfType<WorkflowWaitMatchedEvent>().Single();
        var consumed = history.OfType<WorkflowResumeConsumedEvent>().Single();
        Checks.That(matched.MatchedEventId.Equals(EventId.Create(settings.EventId)) && matched.WaitId.Equals(consumed.WaitId), "exact accepted E wait consumed by the actual first body");
        var bodyFact = history.OfType<WorkflowStepCompletedEvent>().Single(fact => fact.CommandId.Equals(consumed.CommandId));
        var bodyRow = delivered.Single(row => Recorder.Source(row) == bodyFact.EventId.Value);
        using (var json = JsonDocument.Parse(bodyRow.Payload))
        {
            var value = json.RootElement;
            Checks.That(value.GetProperty("lifecycleName").GetString() == "StepCompleted" && value.GetProperty("stepPath").GetString() == bodyFact.StepPath &&
                value.GetProperty("stepOperationId").GetString() == output.OperationId && value.GetProperty("attemptNumber").GetInt32() == output.Attempt,
                "actual consuming command fact owns named-step lifecycle operation and ordinal");
        }
        Checks.That(recorder.BodyCalls == 1 && recorder.Public.Count == 1, "one controlled body/public dispatch observation");
        var publicRow = recorder.Public.Single();
        Checks.That(publicRow.Output == output, "published and terminal typed outputs agree");
        var auditServices = new ServiceCollection(); ConfigureProvider(auditServices);
        await using var audit = auditServices.BuildServiceProvider();
        var outbox = audit.GetRequiredService<IWorkflowOutboxStore>();
        var receiptIds = delivered.Select(row => row.OutboxRecordId).Append(publicRow.RowId).ToArray();
        Checks.That(receiptIds.Distinct().Count() == receiptIds.Length, "authored and internal acknowledgement IDs are distinct");
        await Checks.Until(async () =>
        {
            var states = await Task.WhenAll(receiptIds.Select(row => outbox.GetStateAsync(row, token)));
            return states.All(state => state.HasValue && state.Value == OutboxRecordState.Dispatched);
        }, token);
        await Checks.Until(async () =>
        {
            var inspection = await audit.GetRequiredService<IWorkflowProviderMaintenanceStore>().InspectForMaintenanceAsync(id, token);
            return inspection.Exists && inspection.Blocker is null;
        }, token);
        var binding = (await keys.GetStartedAsync(settings.RunId, token)).Value;
        Checks.That(binding.DefinitionFingerprint == settings.DefinitionFingerprint, "same definition fingerprint across processes");
        var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
        var replay = (await registered.StartOrGetAsync(new SeedInput(7, settings.Correlation), StartIdempotencyKey.Create(settings.RunId), token)).GetHandleOrThrow();
        Checks.That(replay.InstanceId.Equals(id) && await replay.WaitForOutputAsync(token) == output, "idempotent public reopen");
        var after = (await store.LoadCheckpointAsync(id, token)).Value;
        Checks.That(after.StreamVersion == checkpoint.StreamVersion && after.Payload.SequenceEqual(checkpoint.Payload), "terminal replay preserves committed bytes/version");
        Checks.That((await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token)).Select(fact => fact.EventId).SequenceEqual(history.Select(fact => fact.EventId)), "replay adds no facts");
        Checks.That((await inbox.GetAsync(id, EventId.Create(settings.EventId), token)).Value.State == InboxRecordState.Applied, "accepted E consumed once");
        result = new { InstanceId = id.ToString(), binding.DefinitionFingerprint, Output = output, BodyCalls = recorder.BodyCalls, PublicDispatchCalls = recorder.Public.Count,
            PublicEventId = publicRow.EventId, PublicRowId = publicRow.RowId.ToString(), OutboundCause = publicRow.Cause, OriginalCause = settings.Cause,
            LifecycleRows = delivered.Select(row => new { Id = row.OutboxRecordId.ToString(), Sha256 = Checks.Hash(row.Payload), Name = Recorder.Name(row), WireBase64 = Convert.ToBase64String(row.Payload) }).OrderBy(row => row.Id).ToArray(),
            AcknowledgedIds = receiptIds.Select(row => row.ToString()).Order().ToArray(), CheckpointVersion = checkpoint.StreamVersion.Value, CheckpointSha256 = Checks.Hash(checkpoint.Payload), Facts = history.Count };
    }
    else throw new ArgumentException("Unknown role");
    await host.StopAsync(token);
}
finally
{
    if (host is IAsyncDisposable asyncHost) await asyncHost.DisposeAsync();
    else host.Dispose();
}
var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(assembly => assembly.GetName().Name!.StartsWith("OrcaCore", StringComparison.Ordinal))
    .Select(assembly => new { Name = assembly.GetName().Name!, Path = assembly.Location, Sha256 = Checks.Hash(File.ReadAllBytes(assembly.Location)) }).OrderBy(assembly => assembly.Name).ToArray();
File.WriteAllText(outputPath, JsonSerializer.Serialize(new { SchemaVersion = 1, Role = role, Provider = provider, Pid = Environment.ProcessId, settings.RunId, Result = result, Assemblies = assemblies }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"D07 {provider} {role} passed in PID {Environment.ProcessId}.");

void ConfigureProvider(IServiceCollection services)
{
    if (provider == "PostgreSQL") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
    else if (provider == "SQLServer") services.AddOrcaCoreSqlServerDurableProvider(new(connection, "d07"));
    else throw new ArgumentException("Unknown provider");
}

public sealed record Settings(string RunId, string Correlation, string EventId, string Cause, DateTimeOffset OccurredAt, string? InstanceId = null, string? DefinitionFingerprint = null);
public sealed record SeedInput(int Value, string Correlation);
public sealed record Approval(int Amount);
public sealed record WorkflowOutput(int Value, string OperationId, int Attempt);
public sealed class State
{
    public int Value { get; set; }
    public string Correlation { get; set; } = "";
    public string OperationId { get; set; } = "";
    public int Attempt { get; set; }
}
public static class Contracts
{
    public static readonly WorkflowEventContract<Approval> Inbound = WorkflowEventContract<Approval>.Create(EventName.Create("D07-inbound"), new EventContractVersion(3));
    public static readonly WorkflowEventContract<WorkflowOutput> Outbound = WorkflowEventContract<WorkflowOutput>.Create(EventName.Create("D07-outbound"), new EventContractVersion(2));
}
public static class Recipe
{
    public static DurableWorkflowDefinition<SeedInput, WorkflowOutput> Create() =>
        Workflow.Durable<State>(DefinitionId.Parse("9e98a002-4963-47cf-a2e3-5c6a154393ce"), new DefinitionVersion(2))
            .Init<SeedInput>(input => new State { Value = input.Value, Correlation = input.Correlation })
            .Wait(Contracts.Inbound, state => CorrelationId.Create(state.Value.Correlation), TimeSpan.FromHours(1))
            .Then<Consume>().WithStepTimeout(TimeSpan.FromSeconds(30)).WithRetry(1)
            .Publish(Contracts.Outbound, state => CorrelationId.Create(state.Value.Correlation), state => new WorkflowOutput(state.Value.Value, state.Value.OperationId, state.Value.Attempt))
            .End(state => new WorkflowOutput(state.Value.Value, state.Value.OperationId, state.Value.Attempt)).Build();
}
public sealed class Consume(Settings settings, Recorder recorder) : IStep<State>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        var resumed = context.ResumedEvent ?? throw new InvalidOperationException("First consuming step lost resumed envelope");
        Checks.That(resumed.EventId.Equals(EventId.Create(settings.EventId)) && resumed.CausationEventId!.Equals(EventId.Create(settings.Cause)), "resumed E and original C remain distinct");
        Checks.That(resumed.CorrelationId.Equals(CorrelationId.Create(settings.Correlation)) && resumed.OccurredAt.EqualsExact(settings.OccurredAt) && resumed.EventContract.Equals(Contracts.Inbound), "resumed correlation/original UTC/typed descriptor version");
        var payload = resumed.GetPayload(Contracts.Inbound);
        Checks.That(payload.Amount == 42, "version3 typed resumed payload");
        Interlocked.Increment(ref recorder.BodyCalls);
        context.State.Value += payload.Amount;
        context.State.OperationId = context.Execution.OperationId.ToString();
        context.State.Attempt = context.Execution.AttemptNumber;
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
public sealed class Recorder(Settings settings) : IWorkflowEventDispatcher, IMessageDispatcher
{
    public int BodyCalls;
    public ConcurrentDictionary<OutboxRecordId, OutboxWrite> Internal { get; } = new();
    public ConcurrentQueue<PublicReceipt> Public { get; } = new();
    public Task<DispatchResult> DispatchAsync(OutboxWrite row, CancellationToken token)
    {
        Checks.That(row.Kind == "workflow-lifecycle-v1", "generic internal dispatcher never receives authored/Continue records");
        var saved = Internal.GetOrAdd(row.OutboxRecordId, row with { Payload = row.Payload.ToArray() });
        Checks.That(saved.Payload.SequenceEqual(row.Payload), "at-least-once internal delivery retains exact row bytes");
        return Task.FromResult(DispatchResult.Success);
    }
    public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent value, CancellationToken token = default)
    {
        var activity = Activity.Current;
        while (activity is not null && activity.OperationName != OrcaCoreDiagnostics.OutboxDispatchActivity) activity = activity.Parent;
        Checks.That(activity?.GetTagItem(OrcaCoreDiagnostics.OutboxKindKey)?.ToString() == OutboxKinds.WorkflowEvent, "public documented dispatch activity identifies authored row");
        var row = new OutboxRecordId(Guid.Parse(activity!.GetTagItem(OrcaCoreDiagnostics.OutboxRecordIdKey)!.ToString()!));
        Checks.That(value.EventContract.Equals(Contracts.Outbound) && value.CorrelationId.Equals(CorrelationId.Create(settings.Correlation)) && value.CausationEventId!.Equals(EventId.Create(settings.EventId)), "authored event cause is resumed E, not original C");
        Checks.That(value.OriginInstanceId.ToString() == settings.InstanceId && value.OriginDefinitionId.ToString() == "9e98a002-4963-47cf-a2e3-5c6a154393ce" && value.OriginDefinitionVersion == new DefinitionVersion(2), "authored origin binding");
        Checks.That(value.OccurredAt.Offset == TimeSpan.Zero, "actual outgoing occurrence is UTC");
        Public.Enqueue(new(row, value.EventId.Value, value.CausationEventId!.Value, value.GetPayload(Contracts.Outbound)));
        return ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.Succeeded());
    }
    public static string? Source(OutboxWrite row) { using var json = JsonDocument.Parse(row.Payload); return json.RootElement.GetProperty("sourceEventId").GetString(); }
    public static string? Name(OutboxWrite row) { using var json = JsonDocument.Parse(row.Payload); return json.RootElement.GetProperty("lifecycleName").GetString(); }
    public static string? Operation(OutboxWrite row) { using var json = JsonDocument.Parse(row.Payload); return json.RootElement.GetProperty("stepOperationId").GetString(); }
}
public sealed record PublicReceipt(OutboxRecordId RowId, string EventId, string Cause, WorkflowOutput Output);
public static class Checks
{
    public static void That(bool condition, string message) { if (!condition) throw new InvalidOperationException("D07: " + message); }
    public static string Hash(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
    public static async Task Until(Func<Task<bool>> condition, CancellationToken token)
    { while (!await condition()) await Task.Delay(20, token); }
}
