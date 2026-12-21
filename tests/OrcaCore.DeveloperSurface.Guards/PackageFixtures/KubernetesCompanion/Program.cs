using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

var references = typeof(SimulatedJobs).Assembly.GetReferencedAssemblies();
Require(references.Any(reference => reference.Name == "OrcaCore"),
    "The packed companion must reference the primary application assembly.");
Require(references.Any(reference => reference.Name == "OrcaCore.Durable.Hosting"),
    "The packed companion must reference the durable host assembly.");

foreach (var report in Enum.GetValues<ReportCase>())
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    try
    {
        await RunAsync(report, deadline.Token);
    }
    catch (Exception failure)
    {
        throw new InvalidOperationException($"Packed companion case {report} failed.", failure);
    }
}
Console.WriteLine("Packed companion verified: valid terminal report and trusted stop for stale UID and nonterminal reports.");

static async Task RunAsync(ReportCase scenario, CancellationToken token)
{
    var jobs = new SimulatedJobs();
    var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var pool = ResourcePoolName.Create("kubernetes-submit");
    var services = new ServiceCollection();
    var definition = Workflow.Durable<JobState>(
            DefinitionId.Parse("a5237c34-087c-4027-a2ae-af4209050ac7"), DefinitionVersion.Initial)
        .Init<JobRequest>(input => new JobState(input))
        .CompleteWithin(TimeSpan.FromMinutes(5))
        .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool)), leased => leased
            .Then<SubmitJobStep>()
            .Wait(EventContracts.JobTerminal, state => state.Value.Request.Correlation)
            .Then<ValidateTerminalJobStep>()
            .If(state => state.Value.Rejected, branch => branch.Delay(TimeSpan.FromMinutes(10))))
        .End(state => state.Value.Terminal ?? throw new InvalidOperationException("Terminal payload required."))
        .Build();
    services.AddSingleton(jobs);
    services.AddSingleton<IProtectedEffectReader>(jobs);
    services.AddSingleton(new ProtectedEffectPolicy(typeof(SubmitJobStep), jobs.Issuer, typeof(ValidateTerminalJobStep)));
    services.AddSingleton(rejected);
    services.AddTransient<SubmitJobStep>();
    services.AddTransient<ValidateTerminalJobStep>();
    services.AddOrcaCoreInMemoryDurableProvider();
    services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
        ResourcePools = new()
        {
            PartitionId = ResourceGovernancePartitionId.Create("packed-companion"),
            Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromHours(1))]
        }
    }).AddWorkflow(definition);

    await using var provider = services.BuildServiceProvider();
    var running = new Stack<IHostedService>();
    try
    {
        foreach (var service in provider.GetServices<IHostedService>())
        {
            await service.StartAsync(token);
            running.Push(service);
        }

        var handle = provider.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var request = new JobRequest("first", CorrelationId.Create("first"));
        var start = await handle.StartOrGetAsync(request, StartIdempotencyKey.Create(request.Name), token);
        var first = start.GetHandleOrThrow();
        var wait = await ObserveAsync("the original callback wait", async () => CheckActiveWaits(await first.GetSnapshotAsync(token))
            .SingleOrDefault(), token);
        Require(request.Correlation.Equals(wait.CorrelationId),
            "The callback wait must match the original job correlation ID.");
        var job = jobs.Get(request.Name);
        var leaseToken = LeaseProtectionToken.Parse(job.ProtectionToken);
        var pools = provider.GetRequiredService<IDurableResourcePoolManagement>();
        var leases = provider.GetRequiredService<IDurableResourceLeaseDiagnostics>();
        var recovery = provider.GetRequiredService<IDurableResourceLeaseRecovery>();
        var original = (await leases.GetAsync(leaseToken, token))?.Tickets.Single()
            ?? throw new InvalidOperationException("Expected one active ticket.");
        var nextRequest = new JobRequest("second", CorrelationId.Create("second"));
        var next = (await handle.StartOrGetAsync(nextRequest, StartIdempotencyKey.Create(nextRequest.Name), token)).GetHandleOrThrow();
        await ObserveAsync("the successor to queue", async () => await pools.GetAsync(pool, token) is { ReservedUnits: 1, QueuedRequestCount: 1 }
            ? next : null, token);
        Require(!jobs.Submitted(nextRequest.Name), "A queued workflow submitted early.");

        if (scenario == ReportCase.Valid)
            jobs.Stop(request.Name, job);
        var report = new JobTerminal(scenario == ReportCase.StaleUid ? "stale-uid" : job.Uid,
            job.OperationId, job.ProtectionToken, IsTerminal: scenario != ReportCase.Nonterminal);
        var input = WorkflowInboundEvent<JobTerminal>.Create(EventContracts.JobTerminal, EventId.Create("terminal"),
            request.Correlation, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(first.InstanceId), report);
        var accepted = await provider.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(input, token);
        Require(accepted is WorkflowEventAcceptanceResult.Accepted, "Terminal event was not accepted.");

        if (scenario == ReportCase.Valid)
        {
            Require(await start.WaitForOutputAsync(token) == report, "Valid terminal output changed.");
        }
        else
        {
            await rejected.Task.WaitAsync(token);
            Require(jobs.StopChecked == (scenario == ReportCase.MatchingButStillRunning),
                "Only a matching terminal report should reach the independent stop check.");
            await ObserveAsync("the rejected report to leave the callback wait", async () =>
            {
                var snapshot = await first.GetSnapshotAsync(token);
                return snapshot.Status == WorkflowInstanceStatus.Waiting && CheckActiveWaits(snapshot).Count == 0 ? snapshot : null;
            }, token);
            // The validator returned without terminal evidence. The same ticket stays reserved.
            Require(await leases.GetAsync(leaseToken, token) is { Status: DurableResourceLeaseObligationStatus.AmbiguousHeld } held &&
                held.Tickets.Single() == original, "An unproven report must leave the original ticket ambiguously held.");
            await RequireWaitingAsync(pools, jobs, pool, nextRequest.Name, token);
            var secondReport = WorkflowInboundEvent<JobTerminal>.Create(EventContracts.JobTerminal,
                EventId.Create("terminal-again"), request.Correlation, null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(first.InstanceId), report);
            Require(await provider.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(secondReport, token)
                is WorkflowEventAcceptanceResult.Accepted, "The second report was not independently accepted.");
            Require(await leases.GetAsync(leaseToken, token) is { Status: DurableResourceLeaseObligationStatus.AmbiguousHeld } afterSecond &&
                afterSecond.Tickets.Single() == original, "A second unproven report changed the original ticket.");
            await RequireWaitingAsync(pools, jobs, pool, nextRequest.Name, token);
            Require(await first.GetOutputAsync(token) is WorkflowOutputResult<JobTerminal>.Pending,
                "A second unproven report completed the workflow.");
            Require(await first.RequestCancellationAsync(token) == WorkflowCancellationRequestStatus.Requested,
                "Cancellation of the pending workflow was not accepted.");
            var quarantined = await ObserveAsync("the original lease to quarantine", async () => await leases.GetAsync(leaseToken, token)
                is { Status: DurableResourceLeaseObligationStatus.Quarantined } found ? found : null, token);
            Require(quarantined.Tickets.Single() == original, "Quarantine changed the original ticket.");
            var confirmation = StopConfirmationId.Create("stop-first");
            await RequireWaitingAsync(pools, jobs, pool, nextRequest.Name, token);
            Require(await ConfirmIfStoppedAsync(jobs, recovery, request.Name, job, confirmation, token) is null,
                "The reconciler confirmed live work.");
            jobs.Stop(request.Name, job);
            Require(await ConfirmIfStoppedAsync(jobs, recovery, request.Name, job with { Uid = "stale-uid" }, confirmation, token) is null,
                "The reconciler confirmed a different incarnation.");
            await RequireWaitingAsync(pools, jobs, pool, nextRequest.Name, token);
            Require(await ConfirmIfStoppedAsync(jobs, recovery, request.Name, job, confirmation, token)
                == ProtectedWorkStopConfirmationStatus.Released, "Trusted stop did not release the original ticket.");
            Require(await ConfirmIfStoppedAsync(jobs, recovery, request.Name, job, confirmation, token)
                == ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, "Replay did not return the original confirmation.");
        }

        await ObserveAsync("the successor to enter its wait", async () => CheckActiveWaits(await next.GetSnapshotAsync(token))
            .SingleOrDefault(), token);
        var nextToken = LeaseProtectionToken.Parse(jobs.Get(nextRequest.Name).ProtectionToken);
        Require(nextToken != leaseToken, "The successor reused the original protection token.");
        Require(await leases.GetAsync(nextToken, token) is { Status: DurableResourceLeaseObligationStatus.Held } successor &&
            successor.Tickets.Single().TicketId != original.TicketId, "The successor did not receive a separate ticket.");
    }
    finally
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        foreach (var service in running) await service.StopAsync(stop.Token);
    }
}

static async ValueTask RequireWaitingAsync(IDurableResourcePoolManagement pools, SimulatedJobs jobs,
    ResourcePoolName pool, string queuedJob, CancellationToken token)
{
    Require(await pools.GetAsync(pool, token) is { ReservedUnits: 1, QueuedRequestCount: 1 } &&
        !jobs.Submitted(queuedJob), "The successor advanced before stop confirmation.");
}

static async ValueTask<ProtectedWorkStopConfirmationStatus?> ConfirmIfStoppedAsync(SimulatedJobs jobs,
    IDurableResourceLeaseRecovery recovery, string name, JobSubmission job, StopConfirmationId id, CancellationToken token)
{
    if (!jobs.ObservedStopped(name, job)) return null;
    return await recovery.ConfirmProtectedWorkStoppedAsync(LeaseProtectionToken.Parse(job.ProtectionToken), id, token);
}

static IReadOnlyList<ActiveWaitSnapshot> CheckActiveWaits(WorkflowInstanceSnapshot snapshot)
{
    if (snapshot.Failure is { } failure)
        throw new InvalidOperationException($"Workflow {snapshot.InstanceId} reported {failure.Message}.");
    return snapshot.ActiveWaits;
}

static async Task<T> ObserveAsync<T>(string condition, Func<Task<T?>> query, CancellationToken token) where T : class
{
    using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
    try
    {
        do
        {
            if (await query() is { } found) return found;
        } while (await ticks.WaitForNextTickAsync(token));
    }
    catch (OperationCanceledException failure) when (token.IsCancellationRequested)
    {
        throw new TimeoutException($"Timed out waiting for {condition}.", failure);
    }
    throw new InvalidOperationException($"Stopped waiting for {condition}.");
}

static void Require(bool assertion, string message)
{
    if (!assertion) throw new InvalidOperationException(message);
}

internal enum ReportCase { Valid, StaleUid, Nonterminal, MatchingButStillRunning }
internal sealed record JobRequest(string Name, CorrelationId Correlation);
internal sealed record JobSubmission(string Uid, string OperationId, string ProtectionToken);
internal sealed record JobTerminal(string JobUid, string OperationId, string ProtectionToken, bool IsTerminal);
internal sealed record JobState(JobRequest Request, JobSubmission? Submitted = null, JobTerminal? Terminal = null, bool Rejected = false);

internal static class EventContracts
{
    internal static readonly WorkflowEventContract<JobTerminal> JobTerminal =
        WorkflowEventContract<JobTerminal>.Create(EventName.Create("job-terminal"), EventContractVersion.Initial);
}

// A test-local Job API. Production adapters must obtain stop proof from their external system.
internal sealed class SimulatedJobs : IProtectedEffectReader
{
    private sealed record Job(JobSubmission Identity, bool Stopped);
    private readonly ConcurrentDictionary<string, Job> submitted = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<Guid, JobSubmission> submissions = new();
    private readonly ConcurrentDictionary<Guid, JobSubmission> validations = new();
    public ProtectedEffectIssuer Issuer { get; } = new("packed-companion", 1, "job-status-v1");

    public ValueTask<ProtectedEffectEvidence?> ReadAsync(ProtectedEffectQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!query.Failed && query.Submission is null && submissions.TryGetValue(query.Correlation, out var job))
            return new(new ProtectedEffectEvidence(Issuer, query.Correlation, query.OccurrenceDigest,
                ProtectedEffectVerdict.Accepted, $"submit-{query.Correlation:N}", $"jobs/{job.Uid}/accepted", job.Uid));

        if (!query.Failed && query.Submission is { } prior && prior.Issuer == Issuer &&
            submissions.TryGetValue(prior.Correlation, out job) && prior.ExternalIncarnation == job.Uid &&
            validations.TryGetValue(query.Correlation, out var stopped) && stopped == job)
            return new(new ProtectedEffectEvidence(Issuer, query.Correlation, query.OccurrenceDigest,
                ProtectedEffectVerdict.Terminal, $"stop-{query.Correlation:N}", $"jobs/{job.Uid}/stopped",
                job.Uid, prior.Correlation));

        return new((ProtectedEffectEvidence?)null);
    }

    public bool StopChecked { get; private set; }

    public bool ValidateStop(string name, JobSubmission job)
    {
        StopChecked = true;
        if (!ObservedStopped(name, job)) return false;
        validations[ProtectedEffectQuery.CurrentCorrelation] = job;
        return true;
    }

    public JobSubmission CreateOrObserve(string name, string operationId, string protectionToken)
    {
        var candidate = new JobSubmission(Guid.NewGuid().ToString("N"), operationId, protectionToken);
        var job = submitted.GetOrAdd(name, new Job(candidate, Stopped: false));
        if (job.Identity.OperationId != operationId || job.Identity.ProtectionToken != protectionToken)
            throw new InvalidOperationException("The name belongs to a different submission.");
        submissions[ProtectedEffectQuery.CurrentCorrelation] = job.Identity;
        return job.Identity;
    }

    public JobSubmission Get(string name) => submitted[name].Identity;
    public bool Submitted(string name) => submitted.ContainsKey(name);
    public bool ObservedStopped(string name, JobSubmission job) =>
        submitted.TryGetValue(name, out var actual) && actual.Stopped && actual.Identity == job;

    public void Stop(string name, JobSubmission job)
    {
        submitted.AddOrUpdate(name,
            _ => throw new InvalidOperationException("The job was never created."),
            (_, actual) => actual.Identity == job
                ? actual with { Stopped = true } : throw new InvalidOperationException("The stop identity does not match."));
    }
}

internal sealed class SubmitJobStep(SimulatedJobs jobs) : IStep<JobState>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<JobState> context, CancellationToken token)
    {
        var lease = context.ResourceLease ?? throw new InvalidOperationException("Lease required.");
        var submitted = jobs.CreateOrObserve(context.State.Request.Name, context.Execution.OperationId.Value,
            lease.ProtectionToken.Value);
        context.ReplaceState(context.State with { Submitted = submitted });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

internal sealed class ValidateTerminalJobStep(SimulatedJobs jobs, TaskCompletionSource rejected) : IStep<JobState>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<JobState> context, CancellationToken token)
    {
        var payload = context.ResumedEvent?.GetPayload(EventContracts.JobTerminal)
            ?? throw new InvalidOperationException("Terminal payload required.");
        var lease = context.ResourceLease ?? throw new InvalidOperationException("Lease required.");
        var submitted = context.State.Submitted ?? throw new InvalidOperationException("Job submission required.");
        if (!payload.IsTerminal || payload.JobUid != submitted.Uid || payload.OperationId != submitted.OperationId ||
            payload.ProtectionToken != lease.ProtectionToken.Value || !jobs.ValidateStop(context.State.Request.Name, submitted))
        {
            context.ReplaceState(context.State with { Rejected = true });
            rejected.TrySetResult();
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }

        context.ReplaceState(context.State with { Terminal = payload });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
