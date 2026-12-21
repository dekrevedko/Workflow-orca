using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class CompanionReplayCertification
{
    private static readonly ResourcePoolName Pool = ResourcePoolName.Create("companion-replay");
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
    private static readonly WorkflowEventContract<TerminalReport> Status =
        WorkflowEventContract<TerminalReport>.Create(EventName.Create("companion-terminal"), EventContractVersion.Initial);

    public static async Task RunAsync(Func<IServiceCollection> createProvider, Type providerAssemblyMarker, bool early)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var clock = new Clock(DateTimeOffset.UtcNow);
        var jobs = new JobApi();
        var definition = Workflow.Durable<ReplayState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(_ => new ReplayState(0, null, null))
            .CompleteWithin(TimeSpan.FromHours(2))
            .While(state => state.Value.Occurrence < 2, iteration => iteration
                .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), lease => lease
                    .Then<Submit>().WithRetry(maxAttempts: 2, fixedDelay: RetryDelay).WithStepTimeout(TimeSpan.FromMinutes(2))
                    .Wait(Status, state => CorrelationId.Create(state.Value.Uid!))
                    .Then<Validate>()))
            .End(state => state.Value.Occurrence).Build();

        InstanceId instance;
        TimerId retry;
        await using (var owner = Owner(createProvider, definition, clock, jobs, "initial"))
        {
            await owner.GetServices<IHostedService>().Single(service => service.GetType().Assembly == providerAssemblyMarker.Assembly)
                .StartAsync(token);
            var handle = (await Definition(owner, definition).StartOrGetAsync(17, StartIdempotencyKey.Create("companion-replay"), token))
                .GetHandleOrThrow();
            instance = handle.InstanceId;
            await DriveUntilAsync(owner, instance, () => ValueTask.FromResult(jobs.Attempts.Count > 0), token);
            Assert.Single(jobs.Attempts);
            var stored = await HistoryAsync(owner, instance, token);
            Assert.Empty(stored.OfType<WorkflowWaitRegisteredEvent>());
            Assert.Empty(stored.OfType<WorkflowTerminalEvent>());
            retry = Assert.Single(stored.OfType<WorkflowTimerScheduledEvent>(), timer => timer.FireAt == clock.Now + RetryDelay).TimerId;
        }

        var firstJob = Assert.Single(jobs.Created);
        WatchResponse? accepted = null;
        WaitId? registeredBeforeReport = null;
        if (early)
        {
            accepted = await WatchAsync(createProvider, clock, jobs.Complete(firstJob.Uid, clock.Now), instance, token);
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(accepted.Outcome);
            Assert.Equal(InboxRecordState.Received, accepted.InboxState);
        }

        await using (var replacement = Owner(createProvider, definition, clock, jobs, "retry"))
        {
            var handle = await Definition(replacement, definition).GetInstanceAsync(instance, token);
            Assert.Equal(instance, handle.InstanceId);
            clock.Advance(RetryDelay);
            var timers = replacement.GetRequiredService<ITimerScheduler>();
            var due = Assert.Single(await DurableTimerDelivery.ClaimAsync(timers, 10, TimeSpan.FromMinutes(1), token));
            Assert.Equal(retry, due.Command.TimerId);
            var outcome = await replacement.GetRequiredService<DurableCommandProcessor>().ProcessAsync(due.Command, token);
            Assert.Equal(DurableCommandOutcome.Committed, outcome.Outcome);
            Assert.True(await due.CompleteAsync(token));

            if (!early)
            {
                await DriveUntilAsync(replacement, instance, async () => (await handle.GetSnapshotAsync(token)).ActiveWaits.Count > 0, token);
                var wait = Assert.Single((await handle.GetSnapshotAsync(token)).ActiveWaits);
                Assert.Equal(CorrelationId.Create(firstJob.Uid), wait.CorrelationId);
                registeredBeforeReport = wait.WaitId;
                Assert.Empty((await HistoryAsync(replacement, instance, token)).OfType<WorkflowWaitMatchedEvent>());
            }
        }

        if (!early)
        {
            accepted = await WatchAsync(createProvider, clock, jobs.Complete(firstJob.Uid, clock.Now), instance, token);
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(accepted.Outcome);
        }

        await using var next = Owner(createProvider, definition, clock, jobs, "continuation");
        var reopened = await Definition(next, definition).GetInstanceAsync(instance, token);
        var pools = next.GetRequiredService<IResourcePoolStore>();
        // A dependent loop visit must stop before queuing against its own prior reservation.
        var events = next.GetRequiredService<IWorkflowEventStore>();
        async Task<DurableExecutionEnvelopeV2> ReadAsync() =>
            DurableExecutionEnvelopeV2.Deserialize((await events.LoadCheckpointAsync(instance, token)).Value.Payload);
        await DriveUntilAsync(next, instance, async () => (await ReadAsync()).Fibers.Any(
            f => f.Blocked?.Reason == DurableFiberBlockedReason.Predecessor), token);
        var blocked = await ReadAsync();
        var predecessor = Assert.Single(blocked.Fibers, f => f.Blocked?.Reason == DurableFiberBlockedReason.Predecessor);
        var detached = Assert.Single(blocked.OwnedObligations, o => o.LeasePhase == "Quarantined");
        Assert.Equal(detached.ObligationId, predecessor.Blocked!.ObligationId);
        Assert.Equal(firstJob.Protection, detached.ProtectionToken);
        var firstHistory = await HistoryAsync(next, instance, token);
        var firstMatch = Assert.Single(firstHistory.OfType<WorkflowWaitMatchedEvent>());
        Assert.Equal(accepted!.Event, firstMatch.MatchedEventId);
        if (registeredBeforeReport is not null) Assert.Equal(registeredBeforeReport, firstMatch.WaitId);
        Assert.Equal(firstMatch.WaitId, Assert.Single(firstHistory.OfType<WorkflowResumeConsumedEvent>()).WaitId);
        Assert.Single(jobs.Validations);

        // The fresh watcher reconstructs the same envelope from the API after the first
        // resume. The retained early event was sufficient to drive that resume.
        var redelivery = await WatchAsync(createProvider, clock, jobs.Get(firstJob.Uid), instance, token);
        Assert.Equal(accepted.Event, redelivery.Event);
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(redelivery.Outcome);
        Assert.Equal(InboxRecordState.Applied, redelivery.InboxState);

        // Replacement leaves the previous attempt's ambiguity to trusted recovery.
        var beforeConfirmation = (await pools.GetPoolAsync(Pool.Value, token)).Value;
        var oldTicket = Assert.Single(beforeConfirmation.HeldTickets);
        Assert.Equal(instance, oldTicket.HolderInstanceId);
        Assert.Empty(beforeConfirmation.QueuedWaiters);
        Assert.Equal(detached.HolderKey, oldTicket.HolderKey);
        var retainedTicket = Assert.Single(detached.LeaseTickets);
        Assert.Equal(oldTicket.TicketId, Guid.Parse(retainedTicket.TicketId));
        Assert.Equal(oldTicket.ProviderGeneration, retainedTicket.ProviderGeneration);
        Assert.Equal(2, jobs.Attempts.Count);
        Assert.Single(jobs.Created);
        var terminalJob = jobs.Get(firstJob.Uid);
        Assert.NotNull(terminalJob.CompletedAt);
        Assert.Equal(firstJob.Protection, terminalJob.Protection);
        var originalToken = LeaseProtectionToken.Parse(terminalJob.Protection);
        var originalLease = await next.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(originalToken, token);
        Assert.NotNull(originalLease);
        Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, originalLease.Status);
        var confirmation = StopConfirmationId.Create($"stop-{terminalJob.Uid}");
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await next.GetRequiredService<IDurableResourceLeaseRecovery>()
                .ConfirmProtectedWorkStoppedAsync(originalToken, confirmation, token));
        var release = (await pools.GetReleaseEvidenceAsync(originalToken, token)).Value;
        Assert.Equal(oldTicket, Assert.Single(release.ReleasedTickets));
        Assert.Equal(confirmation, release.ConfirmationId);
        await DriveUntilAsync(next, instance, async () => jobs.Created.Count == 2 &&
            (await reopened.GetSnapshotAsync(token)).ActiveWaits.Any(wait => wait.CorrelationId?.Equals(CorrelationId.Create(jobs.Created[1].Uid)) == true),
            token);

        Assert.Equal(3, jobs.Attempts.Count);
        var first = jobs.Attempts[0];
        var replay = jobs.Attempts[1];
        var subsequent = jobs.Attempts[2];
        Assert.Equal("initial", first.Host);
        Assert.NotEqual(first.Host, replay.Host);
        Assert.Equal(first.Job.Uid, replay.Job.Uid);
        Assert.Equal(first.Job.Operation, replay.Job.Operation);
        Assert.Equal(first.Job.Protection, replay.Job.Protection);
        Assert.Equal(first.Job.Spec, replay.Job.Spec);
        Assert.Equal([1, 2], new[] { first.Attempt, replay.Attempt });
        Assert.NotEqual(first.Job.Protection, subsequent.Job.Protection);
        Assert.NotEqual(first.Job.Operation, subsequent.Job.Operation);
        Assert.NotEqual(first.Job.Uid, subsequent.Job.Uid);
        Assert.Equal(1, subsequent.Attempt);
        Assert.Equal(0, first.Job.Spec.Occurrence);
        Assert.Equal(1, subsequent.Job.Spec.Occurrence);
        Assert.Equal(2, jobs.Created.Count);

        var second = await WatchAsync(createProvider, clock, jobs.Complete(subsequent.Job.Uid, clock.Now), instance, token);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(second.Outcome);
        await DriveUntilAsync(next, instance, async () => (await reopened.GetSnapshotAsync(token)).Status == WorkflowInstanceStatus.Completed, token);
        Assert.Equal(2, await reopened.WaitForOutputAsync(token));
        var history = await HistoryAsync(next, instance, token);
        var matches = history.OfType<WorkflowWaitMatchedEvent>().ToArray();
        Assert.Equal([accepted.Event, second.Event], matches.Select(match => match.MatchedEventId));
        Assert.Equal(matches.Select(match => match.WaitId), history.OfType<WorkflowResumeConsumedEvent>().Select(consume => consume.WaitId));
        Assert.Equal([firstJob.Uid, subsequent.Job.Uid], jobs.Validations);
        Assert.Single(history.OfType<WorkflowStartedEvent>());
        Assert.Single(history.OfType<WorkflowCompletedEvent>());
        var remaining = (await pools.GetPoolAsync(Pool.Value, token)).Value;
        Assert.Empty(remaining.HeldTickets);
        Assert.Empty(remaining.QueuedWaiters);
        var normal = (await pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(subsequent.Job.Protection), token)).Value;
        Assert.Null(normal.ConfirmationId);
        Assert.NotEqual(oldTicket.TicketId, Assert.Single(normal.ReleasedTickets).TicketId);
    }

    private static ServiceProvider Owner(Func<IServiceCollection> createProvider, DurableWorkflowDefinition<int, int> definition,
        Clock clock, JobApi jobs, string boot)
    {
        var services = createProvider();
        services.AddSingleton<TimeProvider>(clock.TimeProvider);
        services.AddSingleton(jobs);
        services.AddSingleton<IProtectedEffectReader>(jobs);
        services.AddSingleton(new ProtectedEffectPolicy(typeof(Submit), jobs.Issuer, typeof(Validate)));
        services.AddSingleton(new Boot(boot));
        services.AddTransient<Submit>();
        services.AddTransient<Validate>();
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("companion-replay"),
                Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromHours(1))]
            }
        }).AddWorkflow(definition);
        return BuildWithClock(services, clock);
    }

    internal static ServiceProvider BuildWithClock(IServiceCollection services, Clock clock)
    {
        var provider = services.BuildServiceProvider();
        // The provider decides deadlines and claim expiry from the first grant.
        // Follow the same test clock across every initial and replacement host.
        var scheduler = (IFencedTimerScheduler)provider.GetRequiredService<ITimerScheduler>();
        scheduler.InstanceAuthorityClock.TestUtcNow = () => clock.Now;
        return provider;
    }

    private static DurableDefinitionHandle<int, int> Definition(IServiceProvider provider, DurableWorkflowDefinition<int, int> definition) =>
        provider.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);

    internal static async Task DriveUntilAsync(IServiceProvider owner, InstanceId instance, Func<ValueTask<bool>> condition,
        CancellationToken token)
    {
        var runtime = owner.GetRequiredService<DurableWorkflowRuntime>();
        for (var i = 0; i < 24 && !await condition(); i++)
            await runtime.DriveAsync(instance, token);
        if (await condition()) return;
        var history = await HistoryAsync(owner, instance, token);
        var diagnostic = string.Join(", ", history.Select(workflowEvent => workflowEvent switch
        {
            WorkflowTerminalEvent terminal => $"{terminal.Status}: {terminal.ErrorSummary}",
            WorkflowStepFailedEvent failed => $"{failed.StepPath}: {failed.ErrorSummary}",
            WorkflowParkedEvent parked => $"{parked.Reason}: {parked.ErrorSummary}",
            _ => workflowEvent.GetType().Name
        }));
        Assert.Fail($"The real runtime did not reach the expected checkpoint. Journal: {diagnostic}");
    }

    internal static Task<IReadOnlyList<WorkflowEvent>> HistoryAsync(IServiceProvider provider, InstanceId instance, CancellationToken token) =>
        provider.GetRequiredService<IWorkflowEventStore>().LoadTailAsync(new(instance), StreamVersion.Empty, token);

    private static async Task<WatchResponse> WatchAsync(Func<IServiceCollection> createProvider, Clock clock, Job job,
        InstanceId instance, CancellationToken token)
    {
        var services = createProvider();
        services.AddSingleton<TimeProvider>(clock.TimeProvider);
        services.AddOrcaCoreEventReader(Status);
        services.AddOrcaCoreDurableEventIngress();
        await using var watcher = BuildWithClock(services, clock);
        var id = EventId.Create($"completed-{job.Uid}");
        var report = WorkflowInboundEvent<TerminalReport>.Create(Status, id, CorrelationId.Create(job.Uid), null,
            job.CompletedAt!.Value, new WorkflowEventRoute.Direct(instance), new(job.Uid, job.Operation, job.Protection));
        var outcome = await watcher.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(report, token);
        var durable = (await watcher.GetRequiredService<IWorkflowInboxStore>().GetAsync(instance, id, token)).Value;
        return new(id, outcome, durable.State);
    }

    public sealed record ReplayState(int Occurrence, string? Operation, string? Uid);
    public sealed record TerminalReport(string Uid, string Operation, string Protection);
    private sealed record Boot(string Name);
    private sealed record JobSpec(int Occurrence, string Image);
    private sealed record Job(string Uid, string Operation, string Protection, JobSpec Spec, DateTimeOffset? CompletedAt = null);
    private sealed record SubmitAttempt(string Host, int Attempt, Job Job);
    private sealed record WatchResponse(EventId Event, WorkflowEventAcceptanceResult Outcome, InboxRecordState InboxState);

    private sealed class JobApi : IProtectedEffectReader
    {
        public ProtectedEffectIssuer Issuer { get; } = new("companion-replay", 1, "job-status-v1");
        private readonly Dictionary<Guid, string> submissions = [];
        private readonly Dictionary<Guid, string> validations = [];

        public ValueTask<ProtectedEffectEvidence?> ReadAsync(ProtectedEffectQuery query, CancellationToken ct)
        {
            if (!query.Failed && query.Submission is null && submissions.TryGetValue(query.Correlation, out var uid))
                return new(new ProtectedEffectEvidence(Issuer, query.Correlation, query.OccurrenceDigest,
                    ProtectedEffectVerdict.Accepted, uid + "-accepted", $"jobs/{uid}/accepted", uid));
            if (!query.Failed && query.Submission is { } prior && submissions.TryGetValue(prior.Correlation, out uid)
                && prior.ExternalIncarnation == uid && validations.GetValueOrDefault(query.Correlation) == uid
                && Get(uid).CompletedAt is not null)
                return new(new ProtectedEffectEvidence(Issuer, query.Correlation, query.OccurrenceDigest,
                    ProtectedEffectVerdict.Terminal, uid + "-done", $"jobs/{uid}/complete", uid, prior.Correlation));
            return new((ProtectedEffectEvidence?)null);
        }

        internal void Validate(TerminalReport report)
        {
            var job = Get(report.Uid);
            Assert.Equal(job.Protection, report.Protection);
            Assert.Equal(job.Operation, report.Operation);
            Assert.NotNull(job.CompletedAt);
            validations.Add(ProtectedEffectQuery.CurrentCorrelation, job.Uid);
            Validations.Add(job.Uid);
        }

        private readonly Dictionary<string, Job> byOperation = new(StringComparer.Ordinal);
        internal List<SubmitAttempt> Attempts { get; } = [];
        internal List<Job> Created { get; } = [];
        internal List<string> Validations { get; } = [];

        internal Job CreateOrObserve(string operation, string protection, JobSpec spec, string boot, int attempt)
        {
            var created = !byOperation.TryGetValue(operation, out var job);
            if (created)
            {
                job = new Job($"job-{Created.Count + 1}", operation, protection, spec);
                byOperation.Add(operation, job);
                Created.Add(job);
            }
            Assert.NotNull(job);
            Assert.Equal(spec, job.Spec);
            Assert.Equal(protection, job.Protection);
            Attempts.Add(new SubmitAttempt(boot, attempt, job));
            if (created && Created.Count == 1) throw new IOException("The Job was created but the submit response was lost.");
            submissions.Add(ProtectedEffectQuery.CurrentCorrelation, job.Uid);
            return job;
        }

        internal Job Get(string uid) => byOperation.Values.Single(job => job.Uid == uid);

        internal Job Complete(string uid, DateTimeOffset completedAt)
        {
            var job = Get(uid) with { CompletedAt = completedAt };
            byOperation[job.Operation] = job;
            return job;
        }
    }

    private sealed class Submit(JobApi jobs, Boot boot) : IStep<ReplayState>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<ReplayState> context, CancellationToken cancellationToken)
        {
            var job = jobs.CreateOrObserve(context.Execution.OperationId.Value, context.ResourceLease!.ProtectionToken.Value,
                new(context.State.Occurrence, "example/job:1"), boot.Name, context.Execution.AttemptNumber);
            context.ReplaceState(context.State with { Operation = job.Operation, Uid = job.Uid });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Validate(JobApi jobs) : IStep<ReplayState>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<ReplayState> context, CancellationToken cancellationToken)
        {
            var report = context.ResumedEvent!.GetPayload(Status);
            Assert.Equal(context.State.Uid, report.Uid);
            Assert.Equal(context.State.Operation, report.Operation);
            Assert.Equal(context.ResourceLease!.ProtectionToken.Value, report.Protection);
            jobs.Validate(report);
            context.ReplaceState(context.State with { Occurrence = context.State.Occurrence + 1 });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
