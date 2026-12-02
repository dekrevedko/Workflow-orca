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
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class CompanionTerminalReportTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("stale-uid")]
    [InlineData("nonterminal")]
    public Task CompletedReport_ContinuesUnderOriginalLease(string scenario) =>
        CompanionTerminalReportCertification.RunAsync(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), null, scenario);
}

public static class CompanionTerminalReportCertification
{
    private static readonly ResourcePoolName Pool = ResourcePoolName.Create("ticketed-work");
    private static readonly WorkflowEventContract<Report> Status =
        WorkflowEventContract<Report>.Create(EventName.Create("status"), EventContractVersion.Initial);

    public static async Task RunAsync(IServiceCollection registrations, Type? providerType, string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        var observed = new Observed();
        var job = new FakeJob();
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(key => new State(key))
            .CompleteWithin(TimeSpan.FromHours(2))
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), body => body
                .Then<Submit>()
                .Wait(Status, state => CorrelationId.Create(state.Value.Key), TimeSpan.FromHours(1))
                .Then<Validate>())
            .End(state => state.Value)
            .Build();
        registrations.AddSingleton(observed);
        registrations.AddSingleton(job);
        registrations.AddTransient<Submit>();
        registrations.AddTransient<Validate>();
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("ticketed-status"),
                Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromHours(1))]
            }
        }).AddWorkflow(definition);
        await using var services = registrations.BuildServiceProvider();
        if (providerType is not null)
        {
            await services.GetServices<IHostedService>().Single(service => service.GetType().Assembly == providerType.Assembly)
                .StartAsync(ct);
        }

        var facade = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var first = (await facade.StartOrGetAsync("first", StartIdempotencyKey.Create("first"), ct)).GetHandleOrThrow();
        var runtime = services.GetRequiredService<DurableWorkflowRuntime>();

        // Drive actual provider-backed execution segments without scheduler timing.
        for (var i = 0; i < 12 && (await first.GetSnapshotAsync(ct)).ActiveWaits.Count == 0; i++)
        {
            await runtime.DriveAsync(first.InstanceId, ct);
        }

        var wait = Assert.Single((await first.GetSnapshotAsync(ct)).ActiveWaits);
        Assert.Equal(CorrelationId.Create("first"), wait.CorrelationId);
        var pools = services.GetRequiredService<IResourcePoolStore>();
        var original = Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets);
        Assert.Equal(first.InstanceId, original.HolderInstanceId);
        Assert.NotNull(observed.Operation);
        Assert.NotNull(observed.Token);
        var second = (await facade.StartOrGetAsync("second", StartIdempotencyKey.Create("second"), ct)).GetHandleOrThrow();
        for (var i = 0; i < 12 && (await pools.GetPoolAsync(Pool.Value, ct)).Value.QueuedWaiters.Count == 0; i++)
            await runtime.DriveAsync(second.InstanceId, ct);
        Assert.Equal(second.InstanceId, Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.QueuedWaiters).HolderInstanceId);
        var eventId = EventId.Create("report");
        var message = WorkflowInboundEvent<Report>.Create(
            Status, eventId, wait.CorrelationId, null, DateTimeOffset.UtcNow,
            new WorkflowEventRoute.Direct(first.InstanceId),
            new Report(scenario == "stale-uid" ? "stale-job" : "job-1", observed.Operation, observed.Token, IsTerminal: scenario != "nonterminal"));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(message, ct));
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var matched = await store.LoadTailAsync(new WorkflowStreamId(first.InstanceId), StreamVersion.Empty, ct);
        Assert.Equal(eventId, Assert.Single(matched.OfType<WorkflowWaitMatchedEvent>()).MatchedEventId);
        var registered = Assert.Single(matched.OfType<WorkflowWaitRegisteredEvent>(), e => e.WaitId.Equals(wait.WaitId));
        Assert.NotNull(registered.TimeoutTimerId);
        Assert.Equal(registered.TimeoutTimerId, Assert.Single(matched.OfType<WorkflowTimerCancelledEvent>()).TimerId);

        if (scenario != "valid")
        {
            for (var i = 0; i < 24 && observed.Rejected == 0; i++)
                await runtime.DriveAsync(first.InstanceId, ct);
            Assert.Equal(1, observed.Rejected);
            for (var i = 0; i < 24 && (await first.GetSnapshotAsync(ct)).ActiveWaits.Count == 0; i++)
                await runtime.DriveAsync(first.InstanceId, ct);
            var rewait = Assert.Single((await first.GetSnapshotAsync(ct)).ActiveWaits);
            Assert.NotEqual(wait.WaitId, rewait.WaitId);
            Assert.Equal(wait.CorrelationId, rewait.CorrelationId);
            var rejectionHistory = await store.LoadTailAsync(new WorkflowStreamId(first.InstanceId), StreamVersion.Empty, ct);
            Assert.Contains(rejectionHistory.OfType<WorkflowWaitRegisteredEvent>(), e => e.WaitId.Equals(rewait.WaitId));
            Assert.DoesNotContain(rejectionHistory, e => e is WorkflowParkedEvent or WorkflowTerminalEvent);
            var stillHeld = (await pools.GetPoolAsync(Pool.Value, ct)).Value;
            Assert.Equal(original, Assert.Single(stillHeld.HeldTickets));
            Assert.Equal(second.InstanceId, Assert.Single(stillHeld.QueuedWaiters).HolderInstanceId);
            Assert.False(observed.Validated);

            // The trusted reconciler asks for cancellation while external work is still running.
            Assert.Equal(WorkflowCancellationRequestStatus.Requested, await first.RequestCancellationAsync(ct));
            var token = LeaseProtectionToken.Parse(observed.Token!);
            var diagnostics = services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
            for (var i = 0; i < 24; i++)
            {
                await runtime.DriveAsync(first.InstanceId, ct);
                if ((await diagnostics.GetAsync(token, ct))?.Status == DurableResourceLeaseObligationStatus.Quarantined) break;
            }
            Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, (await diagnostics.GetAsync(token, ct))?.Status);
            var cancellationHistory = await store.LoadTailAsync(new WorkflowStreamId(first.InstanceId), StreamVersion.Empty, ct);
            Assert.Single(cancellationHistory.OfType<WorkflowCancellationRequestedEvent>());
            Assert.Equal(WorkflowInstanceStatus.Cancelled, Assert.Single(cancellationHistory.OfType<WorkflowTerminalEvent>()).Status);
            Assert.Contains(cancellationHistory.OfType<WorkflowWaitCancelledEvent>(), e => e.WaitId.Equals(rewait.WaitId));
            Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets));
            Assert.Equal(second.InstanceId, Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.QueuedWaiters).HolderInstanceId);

            var recovery = services.GetRequiredService<IDurableResourceLeaseRecovery>();
            var confirmation = StopConfirmationId.Create("stopped-" + scenario);
            Assert.Null(await job.ConfirmIfStoppedAsync("job-1", token, confirmation, recovery, ct));
            Assert.Equal(0, job.ConfirmationCalls);
            Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets));
            Assert.Equal(second.InstanceId, Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.QueuedWaiters).HolderInstanceId);
            job.Stop("job-1", token);
            Assert.Null(await job.ConfirmIfStoppedAsync("stale-job", token, confirmation, recovery, ct));
            Assert.Null(await job.ConfirmIfStoppedAsync("job-1", LeaseProtectionToken.Parse("lease-wrong"), confirmation, recovery, ct));
            Assert.Equal(0, job.ConfirmationCalls);
            Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, await job.ConfirmIfStoppedAsync("job-1", token, confirmation, recovery, ct));
            var evidence = (await pools.GetReleaseEvidenceAsync(token, ct)).Value;
            Assert.Equal(confirmation, evidence.ConfirmationId);
            Assert.Equal(original, Assert.Single(evidence.ReleasedTickets));
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, await job.ConfirmIfStoppedAsync("job-1", token, confirmation, recovery, ct));
            var replayEvidence = (await pools.GetReleaseEvidenceAsync(token, ct)).Value;
            Assert.Equal(evidence.ConfirmationId, replayEvidence.ConfirmationId);
            Assert.Equal(evidence.ReleasedAt, replayEvidence.ReleasedAt);
            Assert.Equal(original, Assert.Single(replayEvidence.ReleasedTickets));
            for (var i = 0; i < 24 && !(await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets.Any(t => t.HolderInstanceId.Equals(second.InstanceId)); i++)
                await runtime.DriveAsync(second.InstanceId, ct);
            var successor = Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets);
            Assert.Equal(second.InstanceId, successor.HolderInstanceId);
            Assert.NotEqual(original.TicketId, successor.TicketId);
            return;
        }

        for (var i = 0; i < 12 && !observed.Validated; i++)
        {
            await runtime.DriveAsync(first.InstanceId, ct);
            var events = await store.LoadTailAsync(new WorkflowStreamId(first.InstanceId), StreamVersion.Empty, ct);
            var parked = events.OfType<WorkflowParkedEvent>().SingleOrDefault();
            if (parked is not null)
            {
                Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets));
            }

            Assert.True(parked is null,
                $"Valid matching report parked before validation: {parked?.ErrorSummary}; " +
                $"original ticket={original.TicketId}");
        }

        Assert.True(observed.Validated, "The accepted report must reach validation under the original lease.");
        for (var i = 0; i < 12; i++)
        {
            var output = await first.GetOutputAsync(ct);
            if (output is WorkflowOutputResult<State>.Available available)
            {
                Assert.Equal("first", available.Output.Key);
                Assert.Equal(observed.Operation, available.Output.Operation);
                Assert.Equal("job-1", available.Output.JobUid);
                Assert.True(available.Output.Validated);
                Assert.DoesNotContain((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets, t => t.TicketId == original.TicketId);
                var completedHistory = await store.LoadTailAsync(new WorkflowStreamId(first.InstanceId), StreamVersion.Empty, ct);
                var release = Assert.Single(completedHistory.OfType<WorkflowResourcePoolReleasedEvent>(), e => e.Tickets.Any(t => t.TicketId == original.TicketId));
                Assert.Equal(original, Assert.Single(release.Tickets));
                for (var turn = 0; turn < 24 && !(await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets.Any(t => t.HolderInstanceId.Equals(second.InstanceId)); turn++)
                    await runtime.DriveAsync(second.InstanceId, ct);
                Assert.Equal(second.InstanceId, Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets).HolderInstanceId);
                return;
            }

            await runtime.DriveAsync(first.InstanceId, ct);
        }

        Assert.Fail("The validated report must complete with the expected output.");
    }

    public sealed record State(string Key, string? Operation = null, string? JobUid = null, bool Validated = false);
    public sealed record Report(string ItemId, string SubmissionKey, string Token, bool IsTerminal);

    public sealed class Observed
    {
        public string? Operation;
        public string? Token;
        public bool Validated;
        public int Rejected;
    }

    public sealed class FakeJob
    {
        private string? uid;
        private LeaseProtectionToken? token;
        private bool stopped;
        public int ConfirmationCalls { get; private set; }

        public void Submit(string jobUid, LeaseProtectionToken protectionToken)
        {
            uid = jobUid;
            token = protectionToken;
            stopped = false;
        }

        public void Stop(string jobUid, LeaseProtectionToken protectionToken)
        {
            Assert.Equal(uid, jobUid);
            Assert.Equal(token, protectionToken);
            stopped = true;
        }

        public async ValueTask<ProtectedWorkStopConfirmationStatus?> ConfirmIfStoppedAsync(
            string jobUid, LeaseProtectionToken protectionToken, StopConfirmationId confirmation,
            IDurableResourceLeaseRecovery recovery, CancellationToken ct)
        {
            if (!stopped || jobUid != uid || !Equals(protectionToken, token)) return null;
            ConfirmationCalls++;
            return await recovery.ConfirmProtectedWorkStoppedAsync(protectionToken, confirmation, ct);
        }
    }

    public sealed class Submit(Observed observed, FakeJob job) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            observed.Operation = context.Execution.OperationId.Value;
            observed.Token = context.ResourceLease!.ProtectionToken.Value;
            job.Submit("job-1", context.ResourceLease.ProtectionToken);
            context.ReplaceState(context.State with { Operation = observed.Operation, JobUid = "job-1" });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    public sealed class Validate(Observed observed) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            var report = context.ResumedEvent!.GetPayload(Status);
            if (!report.IsTerminal || report.ItemId != context.State.JobUid || report.SubmissionKey != context.State.Operation || report.Token != context.ResourceLease!.ProtectionToken.Value)
            {
                observed.Rejected++;
                return ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent<Report>(Status, CorrelationId.Create(context.State.Key)));
            }
            Assert.Equal(context.State.Operation, report.SubmissionKey);
            Assert.Equal(context.State.JobUid, report.ItemId);
            Assert.Equal(context.ResourceLease!.ProtectionToken.Value, report.Token);
            observed.Validated = true;
            context.ReplaceState(context.State with { Validated = true });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
