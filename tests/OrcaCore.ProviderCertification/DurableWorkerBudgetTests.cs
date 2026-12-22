using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-689")]
public sealed class DurableWorkerBudgetTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, 500)]
    [InlineData(24, 30000)]
    [InlineData(32, 500)]
    [InlineData(64, 30000)]
    [Trait("AC", "DR-AC-017")]
    [Trait("AC", "DR-AC-005")]
    public async Task InlineResumedAndSharedTurnsStopAtTheirCommandLimit(int commands, int milliseconds)
    {
        await using var fixture = new Fixture(steps: 100);
        await using var worker = fixture.Worker(commands, milliseconds);
        var runtime = worker.GetRequiredService<DurableWorkflowRuntime>();
        var id = await fixture.StartAsync(runtime);
        fixture.AssertExhausted(commands);
        Assert.Equal(commands / 2, fixture.Body.Calls);

        var resumed = await runtime.DriveAsync(id, DurableDriveMode.Required, Token);
        Assert.True(resumed.CommittedProgress);
        fixture.AssertExhausted(commands);
        Assert.Equal(commands, fixture.Body.Calls);

        var shared = await runtime.DriveAsync(id, DurableDriveMode.RequiredShared, Token);
        Assert.True(shared.CommittedProgress);
        fixture.AssertExhausted(Math.Min(32, commands));
        Assert.Equal(commands + Math.Min(32, commands) / 2, fixture.Body.Calls);
        Assert.Equal(TimeSpan.FromMilliseconds(Math.Min(1000, milliseconds)),
            new DurableDriverBudget(commands, TimeSpan.FromMilliseconds(milliseconds)).ForSharedTurn().MaxSegmentDuration);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(24)]
    [InlineData(32)]
    [InlineData(64)]
    public async Task TimedAdmissionYieldsAtLimitAndFollowUpsCommitOneCommandEach(int commands)
    {
        await using var fixture = new Fixture(steps: 4, timed: true);
        await using var worker = fixture.Worker(commands, 30000);
        await fixture.StartAsync(worker.GetRequiredService<DurableWorkflowRuntime>());
        Assert.Equal(commands == 1 ? 1 : 4, fixture.Segments.Count);
        Assert.All(fixture.Segments, item => Assert.Equal(1, item.Commands));
        Assert.Equal(commands == 1 ? 0 : 2, fixture.Body.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BudgetExhaustedBeforeFirstCommand_KeepsContinuationRetryable(bool deadline)
    {
        await using var fixture = new Fixture(steps: 1, deadline: deadline);
        await using var worker = fixture.Worker(64, 1);
        int reads = 0;
        EventStoreCertificationTests.SetClaimClock(fixture.OutboxStore, () =>
        {
            reads++;
            Thread.Sleep(5);
            return DateTimeOffset.UtcNow;
        });
        var id = await fixture.StartAsync(worker.GetRequiredService<DurableWorkflowRuntime>());
        fixture.AssertExhausted(0);
        Assert.True(reads > 0);
        var request = new OutboxClaimRequest(8, default, TimeSpan.FromMinutes(1));
        Assert.Equal(0, await worker.GetRequiredService<DurableContinuationPump>().PumpOnceAsync(request, Token));
        fixture.AssertExhausted(0);
        Assert.Equal(0, fixture.Body.Calls);
        var history = await fixture.EventStore.LoadTailAsync(new(id), StreamVersion.Empty, Token);
        Assert.IsType<WorkflowStartedEvent>(Assert.Single(history));

        EventStoreCertificationTests.SetClaimClock(fixture.OutboxStore, () => DateTimeOffset.UtcNow);
        await using var replacement = fixture.Worker(64, 30000);
        Assert.True(await replacement.GetRequiredService<DurableContinuationPump>().PumpOnceAsync(request, Token) > 0);
        if (deadline) await replacement.GetRequiredService<DurableContinuationPump>().PumpOnceAsync(request, Token);
        Assert.Equal(1, fixture.Body.Calls);
        Assert.Single((await fixture.EventStore.LoadTailAsync(new(id), StreamVersion.Empty, Token))
            .OfType<WorkflowCompletedEvent>());
    }

    [Fact]
    public async Task DelayedDeadlineReadCannotDispatchAnAlreadyAdmittedStepAfterBudget()
    {
        await using var fixture = new Fixture(steps: 1, timed: true);
        await using var seed = fixture.Worker(1, 30000);
        var id = await fixture.StartAsync(seed.GetRequiredService<DurableWorkflowRuntime>());
        fixture.AssertExhausted(1);
        await using var worker = fixture.Worker(64, 1);
        EventStoreCertificationTests.SetClaimClock(fixture.OutboxStore, () =>
        {
            Thread.Sleep(5);
            return DateTimeOffset.UtcNow;
        });
        var result = await worker.GetRequiredService<DurableWorkflowRuntime>().DriveAsync(id, DurableDriveMode.RequiredShared, Token);
        Assert.False(result.CommittedProgress);
        fixture.AssertExhausted(0);
        Assert.Equal(0, fixture.Body.Calls);
        EventStoreCertificationTests.SetClaimClock(fixture.OutboxStore, () => DateTimeOffset.UtcNow);
        await using var replacement = fixture.Worker(64, 30000);
        Assert.Equal(DurableSegmentOutcome.Terminal,
            (await replacement.GetRequiredService<DurableWorkflowRuntime>().DriveAsync(id, Token)).Outcome);
        Assert.Equal(1, fixture.Body.Calls);
    }

    [Fact]
    [Trait("AC", "DR-AC-017")]
    public async Task RunningStepFinishesWithoutSpendingTheNextAdmission()
    {
        await using var fixture = new Fixture(steps: 2);
        await using var seed = fixture.Worker(1, 30000);
        var id = await fixture.StartAsync(seed.GetRequiredService<DurableWorkflowRuntime>());
        fixture.AssertExhausted(1);
        await using var worker = fixture.Worker(64, 500);
        fixture.Body.Delay = TimeSpan.FromMilliseconds(550);
        var result = await worker.GetRequiredService<DurableWorkflowRuntime>().DriveAsync(id, DurableDriveMode.Required, Token);
        Assert.True(result.CommittedProgress);
        fixture.AssertExhausted(1);
        Assert.Equal(1, fixture.Body.Calls);
        var history = await fixture.EventStore.LoadTailAsync(new(id), StreamVersion.Empty, Token);
        Assert.Single(history.OfType<WorkflowStepCompletedEvent>());
    }

    [Fact]
    public void VisitCapsDispatchAndRetryEvenWhenMoreCommandsAreAvailable()
    {
        var dispatch = DurableSegmentResult.PolicyBoundary with { ImmediateDispatchPending = true };
        var retry = DurableSegmentResult.PolicyBoundary with { RetryReady = true };
        var visit = new DurableDriveVisit(DurableDriveMode.Opportunistic, true, Token);
        Assert.True(visit.TryContinue(dispatch));
        Assert.True(visit.TryContinue(dispatch));
        Assert.False(visit.TryContinue(dispatch));
        Assert.True(visit.TryContinue(retry));
        Assert.False(visit.TryContinue(DurableSegmentResult.Yielded));
        var retryVisit = new DurableDriveVisit(DurableDriveMode.RequiredShared, true, Token);
        Assert.True(retryVisit.TryContinue(retry));
        Assert.False(retryVisit.TryContinue(retry));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AcquisitionYieldsBeforeActivationOrQueueCheckpoint(bool queued, bool delayReload)
    {
        var pool = ResourcePoolName.Create("bounded-acquisition");
        await using var fixture = new Fixture(pool);
        await using var seed = fixture.Worker(1, 30000);
        var runtime = seed.GetRequiredService<DurableWorkflowRuntime>();
        var pools = seed.GetRequiredService<IResourcePoolStore>();
        var owner = await fixture.StartAsync(runtime);
        fixture.AssertExhausted(1); // request only
        var target = owner;
        if (queued)
        {
            await runtime.DriveAsync(owner, DurableDriveMode.RequiredShared, Token);
            Assert.Equal(owner, Assert.Single((await pools.GetPoolAsync(pool.Value, Token)).Value.HeldTickets).HolderInstanceId);
            fixture.Segments.Clear();
            target = await fixture.StartAsync(runtime, "second");
            fixture.AssertExhausted(1);
        }

        // The direct drives already consumed these starts and request positions.
        // Isolate the acquisition's own continuation from all older wakes.
        var request = new OutboxClaimRequest(8, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
        {
            Capabilities = runtime.Capabilities,
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue)
        };
        for (var i = 0; i < 8; i++)
        {
            var stale = await fixture.OutboxStore.ClaimAsync(request, Token);
            if (stale.Count == 0) break;
            foreach (var row in stale)
                Assert.True(await fixture.OutboxStore.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, OutboxRecordState.Dispatched, Token));
        }
        Assert.Empty(await fixture.OutboxStore.ClaimAsync(request, Token));
        await using var worker = fixture.Worker(delayReload ? 64 : 1, delayReload ? 500 : 30000);
        fixture.DelayAcquisitionReload = delayReload;
        var result = await worker.GetRequiredService<DurableWorkflowRuntime>()
            .DriveAsync(target, DurableDriveMode.RequiredShared, Token);
        Assert.True(result.CommittedProgress);
        fixture.AssertExhausted(1);
        Assert.Equal(delayReload, fixture.ReloadDelayed);
        var wake = Assert.Single(fixture.Acquisition!.OutboxRecords, row => row.Kind == OutboxKinds.Continue);
        var pending = DurableExecutionEnvelopeV2.Deserialize(fixture.Acquisition.Checkpoint!.Payload);
        Assert.Equal("PendingCommit", Assert.Single(pending.OwnedObligations).LeasePhase);
        Assert.Equal(0, fixture.Body.Calls);
        var held = (await pools.GetPoolAsync(pool.Value, Token)).Value;
        Assert.Equal(owner, Assert.Single(held.HeldTickets).HolderInstanceId);
        Assert.Equal(queued ? 1 : 0, held.QueuedWaiters.Count);
        var events = await fixture.EventStore.LoadTailAsync(new(target), StreamVersion.Empty, Token);
        if (queued) Assert.Single(events.OfType<WorkflowResourcePoolQueuedEvent>());
        else Assert.Single(events.OfType<WorkflowResourcePoolAcquiredEvent>());

        var pump = seed.GetRequiredService<DurableContinuationPump>();
        Assert.Equal(1, await pump.PumpOnceAsync(request, Token));
        Assert.Equal(OutboxRecordState.Dispatched, (await fixture.OutboxStore.GetStateAsync(wake.OutboxRecordId, Token)).Value);
        fixture.AssertExhausted(1);
        var recovered = DurableExecutionEnvelopeV2.Deserialize((await fixture.EventStore.LoadCheckpointAsync(target, Token)).Value.Payload);
        Assert.Equal(queued ? "Queued" : "Held", Assert.Single(recovered.OwnedObligations).LeasePhase);
        if (queued) Assert.Empty(await fixture.OutboxStore.ClaimAsync(request, Token));
        Assert.Equal(0, fixture.Body.Calls);

        // Neither a missing activation checkpoint nor a PendingCommit waiter can strand work.
        for (var i = 0; i < 16; i++)
        {
            await runtime.DriveAsync(owner, DurableDriveMode.RequiredShared, Token);
            if (queued) await runtime.DriveAsync(target, DurableDriveMode.RequiredShared, Token);
        }
        Assert.All(fixture.Segments, segment => Assert.InRange(segment.Commands, 0, 1));
        Assert.Equal(queued ? 2 : 1, fixture.Body.Calls);
        var drained = (await pools.GetPoolAsync(pool.Value, Token)).Value;
        Assert.Empty(drained.HeldTickets);
        Assert.Empty(drained.QueuedWaiters);
        Assert.Single((await fixture.EventStore.LoadTailAsync(new(target), StreamVersion.Empty, Token))
            .OfType<WorkflowCompletedEvent>());
    }

    [Fact]
    public async Task OneCommandTurnsPreserveProtectedCapacityAndCancellationAcrossCompetingKeys()
    {
        var pool = ResourcePoolName.Create("single-owner");
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(value => value)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool)),
                lease => lease.Then<Step>().WithStepTimeout(TimeSpan.FromMinutes(1))).End().Build();
        var body = new Step();
        var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(body);
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("budget"),
                Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromHours(1))]
            },
            OperatingPolicy = new() { MaxCommandsPerSegment = 1 }
        }).AddWorkflow(definition);
        await using var worker = services.BuildServiceProvider();
        var facade = worker.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var runtime = worker.GetRequiredService<DurableWorkflowRuntime>();
        var pools = worker.GetRequiredService<IResourcePoolStore>();
        var first = (await facade.StartOrGetAsync(1, StartIdempotencyKey.Create("first"), Token)).GetHandleOrThrow();
        for (var i = 0; i < 8 && (await pools.GetPoolAsync(pool.Value, Token)).Value.HeldTickets.Count == 0; i++)
            await runtime.DriveAsync(first.InstanceId, DurableDriveMode.RequiredShared, Token);
        var second = (await facade.StartOrGetAsync(2, StartIdempotencyKey.Create("second"), Token)).GetHandleOrThrow();
        await runtime.DriveAsync(second.InstanceId, DurableDriveMode.RequiredShared, Token);
        var events = worker.GetRequiredService<IWorkflowEventStore>();
        var pending = DurableExecutionEnvelopeV2.Deserialize((await events.LoadCheckpointAsync(second.InstanceId, Token)).Value.Payload);
        Assert.Equal("PendingCommit", Assert.Single(pending.OwnedObligations).LeasePhase);
        var held = Assert.Single((await pools.GetPoolAsync(pool.Value, Token)).Value.HeldTickets);
        Assert.Equal(first.InstanceId, held.HolderInstanceId);
        Assert.Equal(0, body.Calls);

        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await second.RequestCancellationAsync(Token));
        await worker.GetRequiredService<DurableContinuationPump>().PumpOnceAsync(
            new OutboxClaimRequest(8, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)), Token);
        for (var i = 0; i < 12; i++)
        {
            await runtime.DriveAsync(second.InstanceId, DurableDriveMode.RequiredShared, Token);
            await runtime.DriveAsync(first.InstanceId, DurableDriveMode.RequiredShared, Token);
        }
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await second.GetSnapshotAsync(Token)).Status);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await first.GetSnapshotAsync(Token)).Status);
        Assert.Equal(1, body.Calls);
        var drained = (await pools.GetPoolAsync(pool.Value, Token)).Value;
        Assert.Empty(drained.HeldTickets);
        Assert.Empty(drained.QueuedWaiters);
    }

    [Fact]
    [Trait("AC", "AC-013")]
    [Trait("AC", "DR-AC-005")]
    [Trait("AC", "DR-AC-014")]
    [Trait("AC", "DR-AC-017")]
    public async Task BudgetCutAfterOneCompletedStepLeavesOneSuccessorForReplacement()
    {
        await using var fixture = new Fixture(steps: 2);
        InstanceId id;
        await using (var first = fixture.Worker(2, 30000))
        {
            id = await fixture.StartAsync(first.GetRequiredService<DurableWorkflowRuntime>());
            fixture.AssertExhausted(2);
            Assert.Equal(1, fixture.Body.Calls);
        }
        var last = fixture.Commits[^1];
        Assert.Single(last.Events.OfType<WorkflowStepCompletedEvent>());
        var reminder = Assert.Single(last.OutboxRecords, row => row.Kind == OutboxKinds.Continue);
        Assert.Equal(OutboxRecordState.Pending, (await fixture.OutboxStore.GetStateAsync(reminder.OutboxRecordId, Token)).Value);
        await using var replacement = fixture.Worker(64, 30000);
        var pump = replacement.GetRequiredService<DurableContinuationPump>();
        var request = new OutboxClaimRequest(8, default, TimeSpan.FromMinutes(1));
        for (var i = 0; i < 8 && await pump.PumpOnceAsync(request, Token) > 0; i++) { }
        var history = await fixture.EventStore.LoadTailAsync(new(id), StreamVersion.Empty, Token);
        Assert.Equal(2, fixture.Body.Calls);
        Assert.Equal(2, history.OfType<WorkflowStepCompletedEvent>().Select(step => step.StepPath).Distinct().Count());
        Assert.Single(history.OfType<WorkflowCompletedEvent>());
        Assert.Equal(OutboxRecordState.Dispatched, (await fixture.OutboxStore.GetStateAsync(reminder.OutboxRecordId, Token)).Value);
    }

    private sealed class Step : IStep<int>
    {
        internal int Calls;
        internal TimeSpan Delay;
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Calls++;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, TimeProvider.System, token);
            return new StepResult.Completed();
        }
    }

    private sealed class Fixture : IProviderCertificationFixture, IDurableDriverObserver, IAsyncDisposable
    {
        private readonly ServiceProvider store = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        private readonly DurableWorkflowDefinition<int> definition;
        internal readonly Step Body = new();
        internal readonly List<(DurableDriverSegmentObservation Outcome, int Commands)> Segments = [];
        private int committed;
        private readonly ResourcePoolName? pool;
        internal readonly List<ProviderCommitBatch> Commits = [];
        internal ProviderCommitBatch? Acquisition;
        internal bool DelayAcquisitionReload;
        internal bool ReloadDelayed;
        private bool delayNextRead;

        internal Fixture(ResourcePoolName pool)
        {
            this.pool = pool;
            definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(value => value)
                .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool)),
                    lease => lease.Then<Step>().WithStepTimeout(TimeSpan.FromMinutes(1))).End().Build();
        }

        internal Fixture(int steps, bool timed = false, bool deadline = false)
        {
            var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(value => value).Then<Step>();
            if (timed) flow = flow.WithStepTimeout(TimeSpan.FromMinutes(1));
            for (var i = 1; i < steps; i++) flow = flow.Then<Step>();
            if (deadline) flow = flow.CompleteWithin(TimeSpan.FromMinutes(5));
            definition = flow.End().Build();
        }

        public IWorkflowEventStore EventStore => store.GetRequiredService<IWorkflowEventStore>();
        public IWorkflowInboxStore InboxStore => (IWorkflowInboxStore)EventStore;
        public IWorkflowStartIdempotencyStore StartIdempotencyStore => (IWorkflowStartIdempotencyStore)EventStore;
        public IWorkflowOutboxStore OutboxStore => (IWorkflowOutboxStore)EventStore;
        public IWorkflowProjectionStore ProjectionStore => (IWorkflowProjectionStore)EventStore;
        public ValueTask DisposeAsync() => store.DisposeAsync();

        internal ServiceProvider Worker(int commands, int milliseconds)
        {
            var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
                .AddSingleton(EventStore.GetType(), EventStore).AddSingleton(Body).AddSingleton<IDurableDriverObserver>(this);
            if (pool is not null) services.AddSingleton(store.GetRequiredService<IDurableResourceGovernanceStore>());
            services.AddSingleton<IWorkflowEventStore>(new DurableHandoffPortProbe(this)
            {
                Inner = EventStore,
                AfterCheckpointRead = async token =>
                {
                    if (!delayNextRead) return;
                    delayNextRead = false;
                    ReloadDelayed = true;
                    await Task.Delay(TimeSpan.FromMilliseconds(550), TimeProvider.System, token);
                },
                Append = async (batch, token) =>
                {
                    var result = await EventStore.AppendAsync(batch, token);
                    if (result.IsSuccess) Commits.Add(batch);
                    if (result.IsSuccess && !batch.Events.Any(item => item is WorkflowStartedEvent)) committed++;
                    if (result.IsSuccess && batch.Events.Any(item =>
                        item is WorkflowResourcePoolAcquiredEvent or WorkflowResourcePoolQueuedEvent))
                    {
                        Acquisition = batch;
                        delayNextRead = DelayAcquisitionReload;
                        DelayAcquisitionReload = false;
                    }
                    return result;
                }
            });
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new()
                {
                    PartitionId = ResourceGovernancePartitionId.Create("budget"),
                    Pools = pool is null ? [] : [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromHours(1))]
                },
                OperatingPolicy = new()
                {
                    MaxCommandsPerSegment = commands,
                    MaxSegmentDuration = TimeSpan.FromMilliseconds(milliseconds)
                }
            }).AddWorkflow(definition);
            return services.BuildServiceProvider();
        }

        internal async Task<InstanceId> StartAsync(DurableWorkflowRuntime runtime, string key = "budget") =>
            (await runtime.StartOrGetAsync<int, int>(key, definition.DefinitionId, definition.DefinitionVersion, 1, Token)).InstanceId;

        internal void AssertExhausted(int commands)
        {
            var segment = Assert.Single(Segments);
            Assert.Equal(nameof(DurableSegmentOutcome.BudgetExhausted), segment.Outcome.Outcome);
            Assert.Equal(commands, segment.Commands);
            Segments.Clear();
        }

        public ValueTask OnSegmentCompletedAsync(DurableDriverSegmentObservation observation, CancellationToken token)
        {
            Segments.Add((observation, committed));
            committed = 0;
            return ValueTask.CompletedTask;
        }

        public ValueTask OnContinuationStartedAsync(DurableContinuationObservation observation, CancellationToken token) =>
            ValueTask.CompletedTask;
    }
}
