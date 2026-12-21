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
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;
using static OrcaCore.ProviderCertification.CompanionTerminalReportCertification;

namespace OrcaCore.ProviderCertification;

public sealed class NormalReleaseHostedWakeTests
{
    [Theory]
    [InlineData("release")]
    [InlineData("resize")]
    [InlineData("confirm-stop")]
    public async Task Promotion_WakesDrainedSuccessorThroughHostedContinuationPump(string promotion)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var clock = new StartupClock();
        var observed = new Observed();
        var pool = ResourcePoolName.Create("normal-release-wake");
        var status = WorkflowEventContract<Report>.Create(EventName.Create("status"), EventContractVersion.Initial);
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(key => new State(key)).CompleteWithin(TimeSpan.FromHours(2))
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool)), body => body
                .Then<Submit>().Wait(status, state => CorrelationId.Create(state.Value.Key), TimeSpan.FromHours(1)).Then<Validate>())
            .End(state => state.Value).Build();
        var registrations = new ServiceCollection();
        registrations.AddSingleton<TimeProvider>(clock);
        registrations.AddSingleton(observed);
        RegisterJob(registrations, new FakeJob());
        registrations.AddTransient<Submit>();
        registrations.AddTransient<Validate>();
        registrations.AddOrcaCoreInMemoryDurableProvider();
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("normal-release-wake"),
                Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromHours(1))] }
        }).AddWorkflow(definition);
        await using var services = registrations.BuildServiceProvider();
        var facade = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var runtime = services.GetRequiredService<DurableWorkflowRuntime>();
        var pools = services.GetRequiredService<IResourcePoolStore>();
        var first = (await facade.StartOrGetAsync("first", StartIdempotencyKey.Create("first"), ct)).GetHandleOrThrow();
        for (var i = 0; i < 24 && (await first.GetSnapshotAsync(ct)).ActiveWaits.Count == 0; i++) await runtime.DriveAsync(first.InstanceId, ct);
        var firstWait = Assert.Single((await first.GetSnapshotAsync(ct)).ActiveWaits);
        var original = Assert.Single((await pools.GetPoolAsync(pool.Value, ct)).Value.HeldTickets);
        Assert.Equal(first.InstanceId, original.HolderInstanceId);
        var firstOperation = Assert.IsType<string>(observed.Operation);
        var firstToken = Assert.IsType<string>(observed.Token);
        var protection = LeaseProtectionToken.Parse(firstToken);
        if (promotion == "confirm-stop")
        {
            Assert.Equal(WorkflowCancellationRequestStatus.Requested, await first.RequestCancellationAsync(ct));
            var diagnostics = services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
            for (var i = 0; i < 24 && (await diagnostics.GetAsync(protection, ct))?.Status != DurableResourceLeaseObligationStatus.Quarantined; i++)
                await runtime.DriveAsync(first.InstanceId, ct);
            Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, (await diagnostics.GetAsync(protection, ct))?.Status);
            Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(pool.Value, ct)).Value.HeldTickets));
        }
        var second = (await facade.StartOrGetAsync("second", StartIdempotencyKey.Create("second"), ct)).GetHandleOrThrow();
        for (var i = 0; i < 24 && (await pools.GetPoolAsync(pool.Value, ct)).Value.QueuedWaiters.Count == 0; i++) await runtime.DriveAsync(second.InstanceId, ct);
        Assert.Equal(second.InstanceId, Assert.Single((await pools.GetPoolAsync(pool.Value, ct)).Value.QueuedWaiters).HolderInstanceId);
        var pump = services.GetRequiredService<DurableContinuationPump>();
        var outbox = services.GetRequiredService<IWorkflowOutboxStore>();
        OutboxClaimRequest Claim() => new(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        var worker = runtime.Capabilities;
        var request = Claim() with { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue), Capabilities = worker };
        var pending = await outbox.ClaimAsync(request, ct);
        Assert.Contains(pending, e => DurableContinuationSignal.Deserialize(e.Payload).InstanceId.Equals(second.InstanceId));
        using (new WorkerSettlement(worker))
        {
            foreach (var entry in pending)
                Assert.True(await outbox.ReleaseAsync(entry.OutboxRecordId, entry.DispatchAttempt, ct));
        }
        var drained = false;
        for (var i = 0; i < 50; i++) if (await pump.PumpOnceAsync(Claim(), ct) == 0) { drained = true; break; }
        Assert.True(drained);
        foreach (var entry in pending) Assert.Equal(OutboxRecordState.Dispatched, (await outbox.GetStateAsync(entry.OutboxRecordId, ct)).Value);
        Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(pool.Value, ct)).Value.HeldTickets));
        Assert.Equal(second.InstanceId, Assert.Single((await pools.GetPoolAsync(pool.Value, ct)).Value.QueuedWaiters).HolderInstanceId);
        Assert.Empty((await second.GetSnapshotAsync(ct)).ActiveWaits);
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        if (promotion == "release")
        {
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(WorkflowInboundEvent<Report>.Create(
                status, EventId.Create("first-report"), Assert.IsType<CorrelationId>(firstWait.CorrelationId), null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(first.InstanceId), new Report("job-1", firstOperation, firstToken, true)), ct));
            for (var i = 0; i < 24 && (await first.GetOutputAsync(ct)) is not WorkflowOutputResult<State>.Available; i++) await runtime.DriveAsync(first.InstanceId, ct);
            Assert.IsType<WorkflowOutputResult<State>.Available>(await first.GetOutputAsync(ct));
        }
        else if (promotion == "resize")
        {
            var management = services.GetRequiredService<IDurableResourcePoolManagement>();
            Assert.IsType<DurableResourcePoolResizeResult.Applied>(await management.ResizeAsync(
                pool, 2, ResourcePoolOperationId.Create("hosted-resize-wake"), ct));
        }
        else
        {
            var job = services.GetRequiredService<FakeJob>();
            var recovery = services.GetRequiredService<IDurableResourceLeaseRecovery>();
            var confirmation = StopConfirmationId.Create("hosted-stop-wake");
            Assert.Null(await job.ConfirmIfStoppedAsync("job-1", protection, confirmation, recovery, ct));
            Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(pool.Value, ct)).Value.HeldTickets));
            job.Stop("job-1", protection);
            Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
                await job.ConfirmIfStoppedAsync("job-1", protection, confirmation, recovery, ct));
        }
        var held = (await pools.GetPoolAsync(pool.Value, ct)).Value.HeldTickets;
        Assert.Equal(promotion == "resize", held.Contains(original));
        var promoted = Assert.Single(held, ticket => ticket.HolderInstanceId.Equals(second.InstanceId));
        Assert.Equal(second.InstanceId, promoted.HolderInstanceId);
        Assert.NotEqual(original.TicketId, promoted.TicketId);
        var service = services.GetServices<IHostedService>().Single(s => s.GetType().Name == "OrcaCoreContinuationPumpHostedService");
        await service.StartAsync(ct);
        try { await clock.StartupComplete.Task.WaitAsync(ct); }
        finally { await service.StopAsync(ct); }
        var successorWait = Assert.Single((await second.GetSnapshotAsync(ct)).ActiveWaits);
        Assert.Equal(CorrelationId.Create("second"), successorWait.CorrelationId);
        var events = await services.GetRequiredService<IWorkflowEventStore>().LoadTailAsync(new WorkflowStreamId(second.InstanceId), StreamVersion.Empty, ct);
        Assert.Equal(promoted, Assert.Single(Assert.Single(events.OfType<WorkflowResourcePoolAcquiredEvent>()).Tickets));
        Assert.Contains(events, e => e is WorkflowStepCompletedEvent);
        Assert.Equal(promoted, Assert.Single((await pools.GetPoolAsync(pool.Value, ct)).Value.HeldTickets,
            ticket => ticket.HolderInstanceId.Equals(second.InstanceId)));
        var secondOperation = Assert.IsType<string>(observed.Operation);
        var secondToken = Assert.IsType<string>(observed.Token);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(WorkflowInboundEvent<Report>.Create(
            status, EventId.Create("second-report"), Assert.IsType<CorrelationId>(successorWait.CorrelationId), null, DateTimeOffset.UtcNow,
            new WorkflowEventRoute.Direct(second.InstanceId), new Report("job-1", secondOperation, secondToken, true)), ct));
        for (var i = 0; i < 24 && (await second.GetOutputAsync(ct)) is not WorkflowOutputResult<State>.Available; i++)
            await runtime.DriveAsync(second.InstanceId, ct);
        var output = Assert.IsType<WorkflowOutputResult<State>.Available>(await second.GetOutputAsync(ct)).Output;
        Assert.Equal("second", output.Key);
        Assert.Equal(secondOperation, output.Operation);
        Assert.Equal("job-1", output.JobUid);
        Assert.True(output.Validated);
    }

    private sealed class StartupClock : TimeProvider
    {
        public TaskCompletionSource StartupComplete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = TimeProvider.System.CreateTimer(callback, state, dueTime, period);
            if (period == TimeSpan.FromSeconds(1)) StartupComplete.TrySetResult();
            return timer;
        }
    }
}
