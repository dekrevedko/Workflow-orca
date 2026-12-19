using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;
using static OrcaCore.ProviderCertification.CompanionReplayCertification;

namespace OrcaCore.ProviderCertification;

public static class CompanionDeadlineCertification
{
    public enum Winner { Attempt, Job, Workflow }

    private static readonly ResourcePoolName Pool = ResourcePoolName.Create("deadline-job");
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Backoff = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ActiveDeadline = TimeSpan.FromSeconds(40);
    private static readonly WorkflowEventContract<Report> Status =
        WorkflowEventContract<Report>.Create(EventName.Create("deadline-job-terminal"), EventContractVersion.Initial);

    public static async Task RunAsync(Func<IServiceCollection> createProvider, Type providerAssemblyMarker, Winner winner)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock(DateTimeOffset.UtcNow);
        var startedAt = clock.Now;
        var workflowLimit = TimeSpan.FromSeconds(winner == Winner.Workflow ? 20 : 60);
        var api = new JobApi(clock, winner);
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(_ => new State(null, null, null))
            .CompleteWithin(workflowLimit)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)),
                lease => lease.Then<Submit>().WithRetry(2, Backoff).WithStepTimeout(AttemptLimit)
                    .Wait(Status, state => CorrelationId.Create(state.Value.Uid!)).Then<Validate>())
            .End(state => state.Value.Outcome!).Build();
        ServiceProvider CreateOwner()
        {
            var services = createProvider();
            services.AddSingleton<TimeProvider>(clock.TimeProvider);
            services.AddSingleton(api);
            services.AddTransient<Submit>();
            services.AddTransient<Validate>();
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new()
                {
                    PartitionId = ResourceGovernancePartitionId.Create("companion-deadlines"),
                    Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromHours(1))]
                }
            }).AddWorkflow(definition);
            return services.BuildServiceProvider();
        }
        DurableDefinitionHandle<int, string> Bind(IServiceProvider services) =>
            services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);

        InstanceId instance;
        TimerId workflowTimer;
        ResourcePoolTicket submittedTicket;
        WorkflowTimerScheduledEvent? retry = null;
        await using (var first = CreateOwner())
        {
            await first.GetServices<IHostedService>().Single(service => service.GetType().Assembly == providerAssemblyMarker.Assembly)
                .StartAsync(token);
            var handle = (await Bind(first).StartOrGetAsync(3, StartIdempotencyKey.Create("companion-deadline"), token)).GetHandleOrThrow();
            instance = handle.InstanceId;
            if (winner == Winner.Attempt)
            {
                await DriveUntilAsync(first, instance, () => ValueTask.FromResult(api.Attempts.Count != 0), token);
                var history = await HistoryAsync(first, instance, token);
                Assert.Empty(history.OfType<WorkflowWaitRegisteredEvent>());
                Assert.Empty(history.OfType<WorkflowTerminalEvent>());
                retry = Assert.Single(history.OfType<WorkflowTimerScheduledEvent>(), timer => timer.WakeupName.EndsWith(":retry:2", StringComparison.Ordinal));
                Assert.Equal(startedAt + AttemptLimit, clock.Now);
                Assert.Equal(clock.Now + Backoff, retry.FireAt);
                Assert.Null(api.ObserveTerminal());
            }
            else
                await DriveUntilAsync(first, instance, async () => (await handle.GetSnapshotAsync(token)).ActiveWaits.Count == 1, token);
            var checkpoint = await CheckpointAsync(first.GetRequiredService<IWorkflowEventStore>(), instance, token);
            Assert.Equal(startedAt + workflowLimit, checkpoint.WorkflowDeadline);
            workflowTimer = Assert.IsType<TimerId>(checkpoint.WorkflowDeadlineTimerId);
            submittedTicket = Assert.Single((await first.GetRequiredService<IResourcePoolStore>().GetPoolAsync(Pool.Value, token)).Value.HeldTickets);
            Assert.Equal(instance, submittedTicket.HolderInstanceId);
        }
        var submitted = Assert.Single(api.Attempts);
        Assert.Equal(startedAt + AttemptLimit, submitted.Deadline);
        Assert.Equal(startedAt + ActiveDeadline, api.Job!.ActiveUntil);

        await using var replacement = CreateOwner();
        var reopened = await Bind(replacement).GetInstanceAsync(instance, token);
        Assert.Equal(instance, reopened.InstanceId);
        var checkpointAfter = await CheckpointAsync(replacement.GetRequiredService<IWorkflowEventStore>(), instance, token);
        Assert.Equal(workflowTimer, checkpointAfter.WorkflowDeadlineTimerId);
        Assert.Equal(startedAt + workflowLimit, checkpointAfter.WorkflowDeadline);
        if (winner == Winner.Workflow)
        {
            clock.Advance(workflowLimit);
            Assert.Null(api.ObserveTerminal());
            await FireOnlyDueAsync(replacement, workflowTimer, clock.Now, token);
            await DriveUntilAsync(replacement, instance, async () => (await reopened.GetSnapshotAsync(token)).Status == WorkflowInstanceStatus.TimedOut, token);
            var timedOut = Assert.Single((await HistoryAsync(replacement, instance, token)).OfType<WorkflowTerminalEvent>());
            Assert.Equal(WorkflowInstanceStatus.TimedOut, timedOut.Status);
            Assert.Contains("WF-DEADLINE-EXCEEDED", timedOut.ErrorSummary);
            Assert.Equal(startedAt + workflowLimit, timedOut.OccurredAt);
            var leaseToken = LeaseProtectionToken.Parse(api.Job.Protection);
            var lease = await replacement.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(leaseToken, token);
            Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, lease?.Status);
            var pools = replacement.GetRequiredService<IResourcePoolStore>();
            Assert.Equal(submittedTicket, Assert.Single((await pools.GetPoolAsync(Pool.Value, token)).Value.HeldTickets));
            clock.Advance(ActiveDeadline - workflowLimit);
            var late = Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(await PublishAsync(replacement, api, instance, token));
            Assert.IsType<WorkflowEventAcceptanceRejection.DirectInstanceTerminal>(late.Reason);
            Assert.Empty((await HistoryAsync(replacement, instance, token)).OfType<WorkflowWaitMatchedEvent>());
            Assert.Equal(WorkflowInstanceStatus.TimedOut, (await reopened.GetSnapshotAsync(token)).Status);
            Assert.Equal(submittedTicket, Assert.Single((await pools.GetPoolAsync(Pool.Value, token)).Value.HeldTickets));
            Assert.Single(api.Attempts);
            return;
        }

        if (winner == Winner.Attempt)
        {
            Assert.NotNull(retry);
            Assert.Equal(new State(null, null, null), await reopened.GetStateAsync<State>(token));
            clock.Advance(Backoff);
            await FireOnlyDueAsync(replacement, retry.TimerId, clock.Now, token);
            await DriveUntilAsync(replacement, instance, async () => (await reopened.GetSnapshotAsync(token)).ActiveWaits.Count == 1, token);
            Assert.Equal(2, api.Attempts.Count);
            var retried = api.Attempts[1];
            Assert.Equal(submitted.Operation, retried.Operation);
            Assert.Equal(2, retried.Ordinal);
            Assert.Equal(startedAt + (2 * AttemptLimit) + Backoff, retried.Deadline);
            Assert.Equal(api.Job.Uid, (await reopened.GetStateAsync<State>(token)).Uid);
            Assert.Null(api.ObserveTerminal());
            api.Succeed();
        }
        else
        {
            clock.Advance(ActiveDeadline - TimeSpan.FromSeconds(1));
            Assert.Null(api.ObserveTerminal());
            Assert.Equal(WorkflowInstanceStatus.Waiting, (await reopened.GetSnapshotAsync(token)).Status);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal("DeadlineExceeded", api.ObserveTerminal());
            Assert.Single(api.Attempts);
        }
        var ingress = await PublishAsync(replacement, api, instance, token);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(ingress);
        await DriveUntilAsync(replacement, instance, async () => (await reopened.GetSnapshotAsync(token)).Status == WorkflowInstanceStatus.Completed, token);
        Assert.Equal(winner == Winner.Job ? "DeadlineExceeded" : "Succeeded", await reopened.WaitForOutputAsync(token));
        var completed = await HistoryAsync(replacement, instance, token);
        Assert.Single(completed.OfType<WorkflowWaitMatchedEvent>());
        Assert.Single(completed.OfType<WorkflowResumeConsumedEvent>());
        Assert.Equal(winner == Winner.Attempt ? 1 : 0, completed.OfType<WorkflowTimerFiredEvent>().Count());
        Assert.Null(completed.OfType<WorkflowTerminalEvent>().FirstOrDefault(fact => fact.Status == WorkflowInstanceStatus.TimedOut));
    }

    private static async Task<DurableExecutionEnvelopeV2> CheckpointAsync(IWorkflowEventStore events, InstanceId instance, CancellationToken token) =>
        DurableExecutionEnvelopeV2.Deserialize((await events.LoadCheckpointAsync(instance, token)).Value.Payload);

    private static async Task FireOnlyDueAsync(IServiceProvider services, TimerId expected, DateTimeOffset now, CancellationToken token)
    {
        var timers = services.GetRequiredService<ITimerScheduler>();
        ((IFencedTimerScheduler)timers).InstanceAuthorityClock.TestUtcNow = () => now;
        var due = Assert.Single(await DurableTimerDelivery.ClaimAsync(timers, 10, TimeSpan.FromMinutes(1), token));
        Assert.Equal(expected, due.Command.TimerId);
        var fired = await services.GetRequiredService<DurableCommandProcessor>().ProcessAsync(due.Command, token);
        Assert.Equal(DurableCommandOutcome.Committed, fired.Outcome);
        Assert.True(await due.CompleteAsync(token));
    }

    private static ValueTask<WorkflowEventAcceptanceResult> PublishAsync(IServiceProvider services, JobApi api, InstanceId instance,
        CancellationToken token)
    {
        var job = api.Job!;
        var outcome = api.ObserveTerminal();
        Assert.NotNull(outcome);
        var evt = WorkflowInboundEvent<Report>.Create(Status, EventId.Create($"job-{job.Uid}-terminal"),
            CorrelationId.Create(job.Uid), null, api.Now, new WorkflowEventRoute.Direct(instance),
            new(job.Uid, job.Operation, job.Protection, outcome));
        return services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(evt, token);
    }

    public sealed record State(string? Uid, string? Operation, string? Outcome);
    public sealed record Report(string Uid, string Operation, string Protection, string Outcome);
    private sealed record Job(string Uid, string Operation, string Protection, DateTimeOffset ActiveUntil);
    private sealed record Attempt(string Operation, int Ordinal, DateTimeOffset? Deadline);

    private sealed class JobApi(Clock clock, Winner winner)
    {
        internal Job? Job { get; private set; }
        internal DateTimeOffset Now => clock.Now;
        internal List<Attempt> Attempts { get; } = [];
        private bool completed;

        internal bool ReturnLate(int ordinal)
        {
            if (winner != Winner.Attempt || ordinal != 1) return false;
            clock.Advance(AttemptLimit);
            return true;
        }

        internal Job CreateOrObserve(Attempt attempt, string protection)
        {
            Attempts.Add(attempt);
            Job ??= new Job("external-job", attempt.Operation, protection, Now + ActiveDeadline);
            Assert.Equal(attempt.Operation, Job.Operation);
            Assert.Equal(protection, Job.Protection);
            return Job;
        }

        internal void Succeed() => completed = true;
        internal string? ObserveTerminal() => completed ? "Succeeded" : Now >= Job!.ActiveUntil ? "DeadlineExceeded" : null;
    }

    private sealed class Submit(JobApi api, IWorkflowEventStore events) : IStep<State>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            var checkpoint = await CheckpointAsync(events, context.Execution.WorkflowInstanceId, cancellationToken);
            var admitted = Assert.Single(checkpoint.Fibers, fiber => fiber.AttemptInFlight);
            var job = api.CreateOrObserve(new(context.Execution.OperationId.Value, context.Execution.AttemptNumber, admitted.TimeoutDeadline),
                context.ResourceLease!.ProtectionToken.Value);
            var uid = api.ReturnLate(context.Execution.AttemptNumber) ? "discarded-late-result" : job.Uid;
            context.ReplaceState(context.State with { Uid = uid, Operation = job.Operation });
            return new StepResult.Completed();
        }
    }

    private sealed class Validate(JobApi api) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            var report = context.ResumedEvent!.GetPayload(Status);
            Assert.Equal(context.State.Uid, report.Uid);
            Assert.Equal(context.State.Operation, report.Operation);
            Assert.Equal(context.ResourceLease!.ProtectionToken.Value, report.Protection);
            Assert.Equal(api.ObserveTerminal(), report.Outcome);
            context.ReplaceState(context.State with { Outcome = report.Outcome });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
