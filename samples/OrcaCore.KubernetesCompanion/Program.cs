using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = bound.Token;
var jobs = new ClusterJobs(
    RequiredEnvironment("ORCA_COMPANION_CONTEXT"),
    RequiredEnvironment("ORCA_COMPANION_NAMESPACE"));
var connection = RequiredEnvironment("ORCA_COMPANION_POSTGRES");
var schema = RequiredEnvironment("ORCA_COMPANION_SCHEMA");
Require(schema.StartsWith("orca_companion_", StringComparison.Ordinal) &&
    Guid.TryParseExact(schema["orca_companion_".Length..], "N", out _), "Expected a dedicated qualification schema.");
if (args.Length == 0)
{
    await using var database = new NpgsqlConnection(connection);
    await database.OpenAsync(token);
    using var identifier = new NpgsqlCommandBuilder();
    await using var createSchema = new NpgsqlCommand($"CREATE SCHEMA {identifier.QuoteIdentifier(schema)}", database);
    await createSchema.ExecuteNonQueryAsync(token);
}
var pool = ResourcePoolName.Create("cluster-job");
var workflowTimeout = TimeSpan.FromMinutes(3);
var definition = Workflow.Durable<JobState>(
        DefinitionId.Parse("91ef3fdb-d2df-4f8a-8d76-333b58fa3269"), DefinitionVersion.Initial)
    .Init<JobRequest>(request => new JobState(request))
    .CompleteWithin(workflowTimeout)
    .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool)), block => block
        .Then<SubmitJob>().WithStepTimeout(TimeSpan.FromSeconds(20))
        .WithRetry(3, TimeSpan.FromSeconds(1))
        .Wait(JobEvents.Terminal, state => state.Value.Request.Correlation, TimeSpan.FromMinutes(2))
        .Then<ApplyReport>()
        // An unproven report cannot exit the scope before the whole-workflow deadline.
        .If(state => state.Value.RejectedReport, unproven => unproven.Delay(workflowTimeout + TimeSpan.FromMinutes(1))))
    .End(state => state.Value.Report ?? throw new InvalidOperationException("Missing report."))
    .Build();

var configuration = new ServiceCollection();
configuration.AddSingleton(jobs);
configuration.AddTransient<SubmitJob>();
configuration.AddTransient<ApplyReport>();
configuration.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, schema));
configuration.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
{
    StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
    ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("cluster-job"),
        Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromMinutes(20))] }
}).AddWorkflow(definition);
await using var services = configuration.BuildServiceProvider();
var handle = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);

if (args is ["--worker"] or ["--first"])
{
    foreach (var service in services.GetServices<IHostedService>())
        await service.StartAsync(token);
    if (args is ["--first"])
    {
        var started = await handle.StartOrGetAsync(JobRequest.Create("first"), StartIdempotencyKey.Create("first"), token);
        Console.WriteLine($"ready {started.GetHandleOrThrow().InstanceId.Value}");
    }
    else Console.WriteLine("ready");
    await Task.Delay(Timeout.InfiniteTimeSpan, token);
    return;
}

var ingressServices = new ServiceCollection();
ingressServices.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, schema));
ingressServices.AddOrcaCoreEventReader(JobEvents.Terminal);
ingressServices.AddOrcaCoreDurableEventIngress();
await using var callbacks = ingressServices.BuildServiceProvider();
var ingress = callbacks.GetRequiredService<IWorkflowEventIngress>();
var pools = services.GetRequiredService<IDurableResourcePoolManagement>();
var leases = services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
var recovery = services.GetRequiredService<IDurableResourceLeaseRecovery>();

using var firstWorker = Launch("--first");
var ready = (await firstWorker.ReadyAsync(token)).Split(' ');
Require(ready.Length == 2, "Missing first worker instance.");
var first = await handle.GetInstanceAsync(InstanceId.Parse(ready[1]), token);
var originalWait = await ObserveAsync("original callback wait", async () =>
    (await first.GetSnapshotAsync(token)).ActiveWaits.SingleOrDefault(), token);
var original = await ObserveAsync("running Job", async () =>
{
    var candidate = await jobs.GetSingleAsync(token);
    return candidate is not null && await jobs.HasActivePodAsync(candidate, token) ? candidate : null;
}, token);
Require(await jobs.CreateOrObserveAsync(JobRequest.Create("first"), original.OperationId, original.ProtectionToken, token)
    == original, "The same operation and manifest returned a different Job.");
try
{
    await jobs.CreateOrObserveAsync(JobRequest.Create("different"), original.OperationId, original.ProtectionToken, token);
    throw new InvalidOperationException("The same operation accepted a different Job manifest.");
}
catch (JobManifestConflict)
{
}
var leaseToken = LeaseProtectionToken.Parse(original.ProtectionToken);
var firstTicket = (await leases.GetAsync(leaseToken, token))?.Tickets.Single()
    ?? throw new InvalidOperationException("Original capacity missing.");

await firstWorker.KillAsync(token);
Require(await jobs.HasActivePodAsync(original, token), "Job stopped when the worker process ended.");
using var replacement = Launch("--worker");
await replacement.ReadyAsync(token);
var reopened = await handle.GetInstanceAsync(first.InstanceId, token);
var existing = await handle.StartOrGetAsync(JobRequest.Create("first"), StartIdempotencyKey.Create("first"), token);
Require(existing.GetHandleOrThrow().InstanceId.Equals(first.InstanceId), "First start key was rebound.");
Require((await reopened.GetSnapshotAsync(token)).ActiveWaits.Single().WaitId.Equals(originalWait.WaitId) &&
    await jobs.GetSingleAsync(token) == original &&
    (await leases.GetAsync(leaseToken, token))?.Tickets.Single() == firstTicket,
    "Worker replacement changed the active wait, Job identity or lease.");

var nextStart = await handle.StartOrGetAsync(JobRequest.Create("next"), StartIdempotencyKey.Create("next"), token);
var next = nextStart.GetHandleOrThrow();
async Task AssertQueuedAsync()
{
    Require(await pools.GetAsync(pool, token) is { ReservedUnits: 1, QueuedRequestCount: 1 } &&
        await jobs.GetSingleAsync(token) == original, "Successor progressed before the original Job had stopped.");
}
await ObserveAsync("successor queued", async () =>
    await pools.GetAsync(pool, token) is { ReservedUnits: 1, QueuedRequestCount: 1 } ? next : null, token);
await AssertQueuedAsync();

var reportMode = RequiredEnvironment("ORCA_COMPANION_CASE");
Require(reportMode is "stale" or "nonterminal", "Expected a recognized qualification case.");
var rejectedReport = reportMode == "stale"
    ? new JobReport(original.Uid + "-stale", original.OperationId, original.ProtectionToken, true)
    : new JobReport(original.Uid, original.OperationId, original.ProtectionToken, false);
var callback = WorkflowInboundEvent<JobReport>.Create(JobEvents.Terminal, EventId.Create($"{original.Uid}-{reportMode}"),
    originalWait.CorrelationId ?? throw new InvalidOperationException("A job status wait requires a correlation ID."), null, DateTimeOffset.UtcNow,
    new WorkflowEventRoute.Correlation(definition.Reference.DefinitionId), rejectedReport);
Require(await ingress.AcceptAsync(callback, token) is WorkflowEventAcceptanceResult.Accepted, "Report intake failed.");
Require(await ingress.AcceptAsync(callback, token) is WorkflowEventAcceptanceResult.Duplicate, "Duplicate intake failed.");
await ObserveAsync("the guarded wait to be consumed before cancellation", async () =>
    (await reopened.GetStateAsync<JobState>(token)).RejectedReport ? reopened : null, token);
await AssertQueuedAsync();
Require(await leases.GetAsync(leaseToken, token) is { Status: DurableResourceLeaseObligationStatus.Held } held &&
    held.Tickets.Single() == firstTicket, "Unproven evidence changed the original ticket.");
Require(await reopened.RequestCancellationAsync(token) == WorkflowCancellationRequestStatus.Requested,
    "Cancellation failed.");
var quarantined = await ObserveAsync("quarantined original lease", async () =>
    (await leases.GetAsync(leaseToken, token)) is { Status: DurableResourceLeaseObligationStatus.Quarantined } found
    ? found : null, token);
Require(quarantined.Tickets.Single() == firstTicket, "Quarantine changed the exact lease ticket.");
Require(await jobs.ObserveTerminalAsync(original, token) is null, "A live Pod passed the terminal proof.");
Require(!await jobs.RequestStopAsync(original with { Uid = Guid.NewGuid().ToString() }, token),
    "Kubernetes accepted a stop for a stale UID.");
Require(await jobs.RequestStopAsync(original, token), "Exact stop request was rejected.");
await AssertQueuedAsync();
await ObserveAsync("terminal status and no active Pods for the exact Job", async () =>
    await jobs.ObserveTerminalAsync(original, token), token);
var stop = StopConfirmationId.Create($"{original.Uid}-stop");
Require(await recovery.ConfirmProtectedWorkStoppedAsync(leaseToken, stop, token) == ProtectedWorkStopConfirmationStatus.Released,
    "Terminal proof did not release the original ticket.");
Require(await recovery.ConfirmProtectedWorkStoppedAsync(leaseToken, stop, token) == ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
    "Replaying confirmed stop was not idempotent.");

await replacement.KillAsync(token);
using var successorWorker = Launch("--worker");
await successorWorker.ReadyAsync(token);
var nextWait = await ObserveAsync("successor callback wait", async () =>
    (await next.GetSnapshotAsync(token)).ActiveWaits.SingleOrDefault(), token);
var successor = (await jobs.ListAsync(token)).Single(job => job != original);
Require(successor.ProtectionToken != original.ProtectionToken && successor.OperationId != original.OperationId,
    "A second occurrence reused the original token or operation.");
Require(await leases.GetAsync(LeaseProtectionToken.Parse(successor.ProtectionToken), token) is
    { Status: DurableResourceLeaseObligationStatus.Held } successorLease &&
    !successorLease.Tickets.Single().TicketId.Equals(firstTicket.TicketId), "The successor has the original ticket.");
await jobs.WaitForCompletionAsync(successor, token);
var terminal = await ObserveAsync("the successor's terminal condition and its Pods", async () =>
    await jobs.ObserveTerminalAsync(successor, token), token);
Require(terminal.Condition == "Complete", "The successor Job failed.");
var successfulReport = new JobReport(successor.Uid, successor.OperationId, successor.ProtectionToken, true);
WorkflowInboundEvent<JobReport> Normalize(ObservedJobTerminal observation) =>
    WorkflowInboundEvent<JobReport>.Create(JobEvents.Terminal, EventId.Create($"{successor.Uid}-{observation.Condition}"),
        nextWait.CorrelationId ?? throw new InvalidOperationException("A job status wait requires a correlation ID."), null, observation.OccurredAt,
        new WorkflowEventRoute.Correlation(definition.Reference.DefinitionId), successfulReport);
Require(await ingress.AcceptAsync(Normalize(terminal), token) is WorkflowEventAcceptanceResult.Accepted,
    "Terminal evidence from the Job watch was not accepted.");
var relisted = await jobs.ObserveTerminalAsync(successor, token) ?? throw new InvalidOperationException("Job evidence disappeared before relist.");
Require(await ingress.AcceptAsync(Normalize(relisted), token) is WorkflowEventAcceptanceResult.Duplicate,
    "The independently relisted terminal report was not deduplicated.");
Require(await nextStart.WaitForOutputAsync(token) == successfulReport, "The valid report did not complete the successor.");
Console.WriteLine($"Kubernetes companion verified {reportMode}: workers {firstWorker.Id} -> {replacement.Id} -> {successorWorker.Id}, original Job {original.Uid}, successor {successor.Uid}.");

static Worker Launch(string mode)
{
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path.");
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true };
    if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(SubmitJob).Assembly.Location);
    start.ArgumentList.Add(mode);
    return new Worker(Process.Start(start) ?? throw new InvalidOperationException("Could not launch a fresh worker."));
}

static string RequiredEnvironment(string key) =>
    Environment.GetEnvironmentVariable(key) is { Length: > 0 } value ? value
        : throw new InvalidOperationException($"Set {key} before launching the native qualification.");

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task<T> ObserveAsync<T>(string condition, Func<Task<T?>> query, CancellationToken token) where T : class
{
    using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
    try
    {
        do
        {
            if (await query() is { } result) return result;
        } while (await ticks.WaitForNextTickAsync(token));
    }
    catch (OperationCanceledException failure) when (token.IsCancellationRequested)
    {
        throw new TimeoutException($"Timed out waiting for {condition}.", failure);
    }
    throw new InvalidOperationException($"Observation ended before {condition}.");
}

internal sealed record JobRequest(string Name, CorrelationId Correlation)
{
    public static JobRequest Create(string name) => new(name, CorrelationId.Create(name));
}
internal sealed record JobIdentity(string Name, string Uid, string OperationId, string ProtectionToken, string ManifestHash);
internal sealed record JobReport(string Uid, string OperationId, string ProtectionToken, bool Terminal);
internal sealed record JobState(JobRequest Request, JobIdentity? Submitted = null, JobReport? Report = null, bool RejectedReport = false);
internal static class JobEvents
{
    public static readonly WorkflowEventContract<JobReport> Terminal =
        WorkflowEventContract<JobReport>.Create(EventName.Create("job-terminal"), EventContractVersion.Initial);
}
internal sealed class SubmitJob(ClusterJobs jobs) : IStep<JobState>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<JobState> context, CancellationToken token)
    {
        var lease = context.ResourceLease ?? throw new InvalidOperationException("No protection token.");
        var job = await jobs.CreateOrObserveAsync(context.State.Request, context.Execution.OperationId.Value,
            lease.ProtectionToken.Value, token);
        context.ReplaceState(context.State with { Submitted = job });
        return new StepResult.Completed();
    }
}
internal sealed class ApplyReport : IStep<JobState>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<JobState> context, CancellationToken token)
    {
        var lease = context.ResourceLease ?? throw new InvalidOperationException("No protection token.");
        var job = context.State.Submitted ?? throw new InvalidOperationException("Missing Job identity.");
        var report = context.ResumedEvent?.GetPayload(JobEvents.Terminal) ?? throw new InvalidOperationException("Missing report.");
        if (!report.Terminal || report.Uid != job.Uid || report.OperationId != job.OperationId ||
            report.ProtectionToken != lease.ProtectionToken.Value)
        {
            context.ReplaceState(context.State with { RejectedReport = true });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
        context.ReplaceState(context.State with { Report = report });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
internal sealed class Worker(Process process) : IDisposable
{
    public int Id => process.Id;
    public async Task<string> ReadyAsync(CancellationToken token)
    {
        var line = await process.StandardOutput.ReadLineAsync(token);
        return line is not null && line.StartsWith("ready", StringComparison.Ordinal) ? line
            : throw new InvalidOperationException($"Worker {process.Id} did not report readiness: {line}");
    }
    public async Task KillAsync(CancellationToken token)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(token);
    }
    public void Dispose()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        process.Dispose();
    }
}
