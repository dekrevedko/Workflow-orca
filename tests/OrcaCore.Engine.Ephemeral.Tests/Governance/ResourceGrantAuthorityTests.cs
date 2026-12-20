using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Engine.Ephemeral.Execution;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Governance;

public sealed class ResourceGrantAuthorityTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TransientPoolName Pool = TransientPoolName.Create("e04-pool");
    private static readonly WorkflowEventContract<Payload> Resume = WorkflowEventContract<Payload>.Create(
        EventName.Create("e04-resume"), EventContractVersion.Initial);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData("pool")]
    [InlineData("throttle")]
    public async Task TransferredGrantObserverFailure_ReturnsUnusedCapacityAndPublishesSelectedFailure(string capacity)
    {
        InstanceId? target = null;
        var returned = Signal();
        var original = new IOException("selected grant observer failure");
        var transfers = 0;
        await using var host = new Host(capacity, observed: (id, stage, _) =>
        {
            if (id != target || stage != EphemeralResourceGrantStage.Transferred) return ValueTask.CompletedTask;
            Interlocked.Increment(ref transfers);
            return ValueTask.FromException(original);
        }, completion: (id, kind) =>
        {
            if (id == target && kind == EphemeralWorkKind.ResourceContinuation) returned.TrySetResult();
            return ValueTask.CompletedTask;
        });
        _ = host.Start(host.Holder<A>(), "holder-a");
        await host.Probe.HolderAEntered.Task.WaitAsync(Guard, Token);
        var step = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State(role)).Then<A>();
        if (capacity == "pool") step = step.WithTransientPool(Pool);
        var victim = (await host.Start(step.End(_ => "done").Build(), "victim").WaitAsync(Guard, Token)).GetHandleOrThrow();
        target = victim.InstanceId;
        await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
        host.Probe.ReleaseA.TrySetResult();
        await returned.Task.WaitAsync(Guard, Token);
        var before = await victim.GetSnapshotAsync(Token);
        Assert.Equal(WorkflowInstanceStatus.Failed, before.Status);
        Assert.Equal(original.Message, before.Failure!.Message);
        Assert.Equal("WF-STEP-UNHANDLED", before.Failure.Code);
        Assert.Empty(host.Probe.VictimCalls());
        Assert.Equal(1, transfers);
        Assert.All(host.Engine.GovernanceSnapshot(), slot => Assert.Equal(0, slot.ActiveSlots));
        await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(before.Failure, (await victim.GetSnapshotAsync(Token)).Failure);
    }

    [Theory]
    [InlineData("pool", "live")]
    [InlineData("throttle", "live")]
    [InlineData("pool", "failure")]
    [InlineData("throttle", "failure")]
    [InlineData("pool", "cancel")]
    [InlineData("throttle", "cancel")]
    [InlineData("pool", "terminate")]
    [InlineData("throttle", "terminate")]
    public async Task AcquiredGrant_IsRecheckedAfterTheEarlierLaneItemChoosesItsOutcome(string capacity, string outcome)
    {
        InstanceId? target = null;
        var siblingEntered = Signal();
        var releaseSibling = Signal();
        var resumeQueued = Signal();
        var cancelled = Signal();
        var resourceReturned = Signal();
        var armQueue = false;
        var transfers = 0;
        var acquiredToken = CancellationToken.None;
        CancellationTokenRegistration registration = default;
        await using var host = new Host(capacity, observed: (id, stage, token) =>
        {
            if (id != target) return ValueTask.CompletedTask;
            if (stage == EphemeralResourceGrantStage.Acquired)
            {
                acquiredToken = token;
                registration = token.UnsafeRegister(_ => cancelled.TrySetResult(), null);
            }
            else Interlocked.Increment(ref transfers);
            return ValueTask.CompletedTask;
        }, enqueued: id =>
        {
            if (id == target && Volatile.Read(ref armQueue)) resumeQueued.TrySetResult();
        }, completion: (id, kind) =>
        {
            if (id == target && kind == EphemeralWorkKind.ResourceContinuation) resourceReturned.TrySetResult();
            return ValueTask.CompletedTask;
        });
        Task<EphemeralEventRouteResult>? delivery = null;
        Task? request = null;
        try
        {
            _ = host.Start(host.Holder<A>(), "holder-a");
            await host.Probe.HolderAEntered.Task.WaitAsync(Guard, Token);
            var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<string>(role => new State(role)).Wait(Resume, state => CorrelationId.Create(state.Value.Role))
                .Parallel<string>(branches => branches
                    .Branch<State>(AuthoredBranchId.Create("resource"), _ => new State("victim"), branch =>
                    {
                        var step = branch.Then<A>();
                        if (capacity == "pool") step = step.WithTransientPool(Pool);
                        step.Return(_ => "resource");
                    })
                    .Branch<State>(AuthoredBranchId.Create("sibling"), _ => new State("sibling"), branch => branch
                        .Then(async (_, _) =>
                        {
                            siblingEntered.TrySetResult();
                            await releaseSibling.Task; // Deliberately ignore request cancellation until this earlier item exits.
                        }).Return(_ => outcome == "failure" ? throw new InvalidOperationException("selected sibling return failure") : "sibling")))
                .WhenAll((parent, _) => parent.Value).End(_ => "done").Build();
            var victim = (await host.Start(definition, "victim").WaitAsync(Guard, Token)).GetHandleOrThrow();
            target = victim.InstanceId;
            delivery = host.Router.RouteToInstanceAsync(victim.InstanceId,
                EphemeralTestEvent<Payload>.Create(EventId.Create("e04-lane"), Resume.EventName,
                    CorrelationId.Create("victim"), new Payload("wake"), host.Clock.GetUtcNow()), Token).AsTask();
            await siblingEntered.Task.WaitAsync(Guard, Token);
            await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
            Volatile.Write(ref armQueue, true);
            host.Probe.ReleaseA.TrySetResult();
            await resumeQueued.Task.WaitAsync(Guard, Token);
            Assert.False(acquiredToken.IsCancellationRequested);
            Assert.Empty(host.Probe.VictimCalls());
            Assert.Equal(1, capacity == "throttle" ? Slot<A>(host).ActiveSlots : Assert.Single(host.Engine.GovernanceSnapshot()).ActiveSlots);
            if (outcome is "cancel" or "terminate")
            {
                request = outcome == "cancel" ? (Task)victim.RequestCancellationAsync(Token).AsTask() : victim.TerminateAsync(Token).AsTask();
                await cancelled.Task.WaitAsync(Guard, Token);
                Assert.True(acquiredToken.IsCancellationRequested); // This exact token is passed to the queued resource item.
            }
            releaseSibling.TrySetResult();
            if (request is not null) await request.WaitAsync(Guard, Token);
            var deliveryError = await Record.ExceptionAsync(() => delivery.WaitAsync(Guard, Token));
            if (outcome is "cancel" or "terminate")
                Assert.True(deliveryError is null or OperationCanceledException, deliveryError?.ToString());
            else Assert.Null(deliveryError);
            await resourceReturned.Task.WaitAsync(Guard, Token);
            if (outcome == "live")
            {
                Assert.Equal("done", await victim.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
                Assert.Single(host.Probe.VictimCalls());
                Assert.Equal(1, transfers);
            }
            else
            {
                Assert.Empty(host.Probe.VictimCalls());
                Assert.Equal(0, transfers);
                if (outcome == "failure") Assert.False(acquiredToken.IsCancellationRequested);
            }
            await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
            var snapshot = await victim.GetSnapshotAsync(Token);
            Assert.Equal(outcome switch
            {
                "live" => WorkflowInstanceStatus.Completed,
                "failure" => WorkflowInstanceStatus.Failed,
                "cancel" => WorkflowInstanceStatus.Cancelled,
                _ => WorkflowInstanceStatus.Terminated
            }, snapshot.Status);
            if (outcome == "failure") Assert.Contains("Branch return projection failed", snapshot.Failure!.Message);
            Assert.All(host.Engine.GovernanceSnapshot(), slot => Assert.Equal(0, slot.ActiveSlots));
        }
        finally
        {
            releaseSibling.TrySetResult();
            registration.Unregister();
            if (delivery is not null) _ = await Record.ExceptionAsync(() => delivery.WaitAsync(Guard, CancellationToken.None));
            if (request is not null) _ = await Record.ExceptionAsync(() => request.WaitAsync(Guard, CancellationToken.None));
        }
    }

    [Fact]
    public async Task PreviousContinuationCleanup_CannotDebitANewerTransferredGrantOnTheSameFiber()
    {
        InstanceId? target = null;
        using var releaseProducer = new ManualResetEventSlim();
        var producerHeld = Signal();
        var installedB = Signal();
        var allowB = Signal();
        var oldReturned = Signal();
        var armed = false;
        var enqueues = 0;
        var transfers = 0;
        await using var host = new Host("throttle", observed: (id, stage, _) =>
        {
            if (id == target && stage == EphemeralResourceGrantStage.Transferred && Interlocked.Increment(ref transfers) == 2)
            {
                installedB.TrySetResult();
                return new ValueTask(allowB.Task);
            }
            return ValueTask.CompletedTask;
        }, enqueued: id =>
        {
            if (id != target || !Volatile.Read(ref armed) || Interlocked.Increment(ref enqueues) != 1) return;
            producerHeld.TrySetResult();
            Assert.True(releaseProducer.Wait(Guard));
        }, completion: (id, kind) =>
        {
            if (id == target && kind == EphemeralWorkKind.ResourceContinuation) oldReturned.TrySetResult();
            return ValueTask.CompletedTask;
        });
        try
        {
            _ = host.Start(host.Holder<A>(), "holder-a");
            _ = host.Start(host.Holder<B>(), "holder-b");
            await Task.WhenAll(host.Probe.HolderAEntered.Task, host.Probe.HolderBEntered.Task).WaitAsync(Guard, Token);
            var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<string>(role => new State(role)).Then<A>().Then<B>().End(_ => "done").Build();
            var victim = (await host.Start(definition, "victim").WaitAsync(Guard, Token)).GetHandleOrThrow();
            target = victim.InstanceId;
            await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
            Volatile.Write(ref armed, true);
            host.Probe.ReleaseA.TrySetResult(); // Holder delivery may be executing the producer hook inline; do not join it here.
            await producerHeld.Task.WaitAsync(Guard, Token);
            await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
            Assert.Equal("A", Assert.Single(host.Probe.VictimCalls()).Kind);
            host.Probe.ReleaseB.TrySetResult();
            await installedB.Task.WaitAsync(Guard, Token);
            Assert.Equal(1, Slot<B>(host).ActiveSlots);
            releaseProducer.Set();
            await oldReturned.Task.WaitAsync(Guard, Token);
            Assert.Equal(1, Slot<B>(host).ActiveSlots);
            Assert.DoesNotContain(host.Probe.VictimCalls(), call => call.Kind == "B");
            allowB.TrySetResult();
            Assert.Equal("done", await victim.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
            await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
            Assert.Equal(new[] { "A", "B" }, host.Probe.VictimCalls().Select(call => call.Kind));
            Assert.All(host.Engine.GovernanceSnapshot(), slot => Assert.Equal(0, slot.ActiveSlots));
        }
        finally
        {
            releaseProducer.Set();
            allowB.TrySetResult();
        }
    }

    [Fact]
    public async Task ReplacedEqualTextBlock_CannotUseAnOlderTypesGrantAfterTimerRollback()
    {
        InstanceId? target = null;
        var oldReturned = Signal();
        await using var host = new Host("throttle", completion: (id, kind) =>
        {
            if (id == target && kind == EphemeralWorkKind.ResourceContinuation) oldReturned.TrySetResult();
            return ValueTask.CompletedTask;
        });
        _ = host.Start(host.Holder<A>(), "holder-a");
        _ = host.Start(host.Holder<B>(), "holder-b");
        await Task.WhenAll(host.Probe.HolderAEntered.Task, host.Probe.HolderBEntered.Task).WaitAsync(Guard, Token);
        var firstThrow = Signal();
        var attempts = 0;
        var chooseA = true;
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State(role)).Delay(TimeSpan.FromSeconds(1))
            .Parallel<string>(branches => branches
                .Branch<State>(AuthoredBranchId.Create("resource"), _ => new State("victim"), branch => branch
                    .If(_ => Volatile.Read(ref chooseA), yes => yes.Then<A>(), no => no.Then<B>()).Return(_ => "resource"))
                .Branch<State>(AuthoredBranchId.Create("control"), _ => new State("control"), branch => branch
                    .If(_ =>
                    {
                        if (Interlocked.Increment(ref attempts) != 1) return true;
                        firstThrow.TrySetResult();
                        host.Fault.FailNextRead();
                        return false;
                    }, yes => yes.Then(_ => ValueTask.CompletedTask), no => no.Delay(TimeSpan.FromSeconds(1))).Return(_ => "control")))
            .WhenAll((parent, _) => parent.Value)
            .Wait(Resume, _ => CorrelationId.Create("finish")).End(_ => "done").Build();
        var victim = (await host.Start(definition, "victim").WaitAsync(Guard, Token)).GetHandleOrThrow();
        target = victim.InstanceId;
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await firstThrow.Task.WaitAsync(Guard, Token);
        await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
        await Until(() => !host.Engine.IsTimerDispatching);
        Volatile.Write(ref chooseA, false);
        host.Clock.Advance(TimeSpan.FromMilliseconds(100));
        await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
        await Until(() => Slot<A>(host).WaitDepth == 1 && Slot<B>(host).WaitDepth == 1);
        Assert.Equal(1, Slot<A>(host).WaitDepth);
        Assert.Equal(1, Slot<B>(host).WaitDepth);
        Assert.Empty(host.Probe.VictimCalls());

        host.Probe.ReleaseA.TrySetResult();
        await oldReturned.Task.WaitAsync(Guard, Token); // B remains physically held, so only old A can reach this boundary.
        Assert.Empty(host.Probe.VictimCalls());
        Assert.Equal(0, Slot<A>(host).ActiveSlots);
        Assert.Equal(1, Slot<B>(host).ActiveSlots);

        host.Probe.ReleaseB.TrySetResult();
        await Until(async () => (await victim.GetSnapshotAsync(Token)).ActiveWaits.Any(wait => wait.CorrelationId!.Value == "finish"));
        Assert.Equal("B", Assert.Single(host.Probe.VictimCalls()).Kind);
        var delivery = await host.Router.RouteToInstanceAsync(victim.InstanceId,
            EphemeralTestEvent<Payload>.Create(EventId.Create("e04-finish"), Resume.EventName,
                CorrelationId.Create("finish"), new Payload("finish"), host.Clock.GetUtcNow()), Token);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, delivery.Status);
        Assert.Equal("done", await victim.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
        await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(2, attempts);
        Assert.All(host.Engine.GovernanceSnapshot(), slot => Assert.Equal(0, slot.ActiveSlots));
    }

    private static OrcaCore.Engine.Ephemeral.Governance.GovernanceDebugSnapshot Slot<TStep>(Host host) =>
        Assert.Single(host.Engine.GovernanceSnapshot(), slot => slot.Name == typeof(TStep).AssemblyQualifiedName);
    private static Task Until(Func<bool> predicate) => Until(() => Task.FromResult(predicate()));
    private static async Task Until(Func<Task<bool>> predicate)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(Guard);
        while (!await predicate())
        {
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    [Theory]
    [InlineData("pool", false)]
    [InlineData("pool", true)]
    [InlineData("throttle", false)]
    [InlineData("throttle", true)]
    public async Task ResumedEvent_RemainsAvailableUntilPhysicalCapacityAdmission(string capacity, bool contended)
    {
        await using var host = new Host(capacity);
        if (contended)
        {
            _ = host.Start(host.Holder<A>(), "holder-a");
            await host.Probe.HolderAEntered.Task.WaitAsync(Guard, Token);
        }
        var step = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State(role)).Wait(Resume, state => CorrelationId.Create(state.Value.Role)).Then<A>();
        if (capacity == "pool") step = step.WithTransientPool(Pool);
        var definition = step.Then(context =>
        {
            host.Probe.NextEventSeen = context.ResumedEvent is not null;
            return ValueTask.CompletedTask;
        }).End(state => state.Value.Value).Build();
        var victim = (await host.Start(definition, "victim").WaitAsync(Guard, Token)).GetHandleOrThrow();
        var eventId = EventId.Create("e04-payload");
        var correlation = CorrelationId.Create("victim");
        var cause = EventId.Create("e06-before-capacity");
        var occurred = host.Clock.GetUtcNow();
        var delivery = host.Router.RouteAsync(WorkflowInboundEvent<Payload>.Create(
            Resume, eventId, correlation, cause, occurred,
            new WorkflowEventRoute.Direct(victim.InstanceId), new Payload("payload-retained")), Token).AsTask();
        if (contended)
        {
            await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
            Assert.Empty(host.Probe.VictimCalls());
            host.Probe.ReleaseA.TrySetResult();
        }
        Assert.Equal(EphemeralEventRouteStatus.Accepted, (await delivery.WaitAsync(Guard, Token)).Status);
        Assert.Equal("payload-retained", await victim.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
        var call = Assert.Single(host.Probe.VictimCalls());
        var resumed = Assert.IsType<EventEnvelope>(call.Event);
        Assert.Equal(eventId, resumed.EventId);
        Assert.Equal(correlation, resumed.CorrelationId);
        Assert.Equal(cause, resumed.CausationEventId);
        Assert.Equal(occurred, resumed.OccurredAt);
        Assert.Equal(Resume.EventName, resumed.EventContract.EventName);
        Assert.Equal(Resume.Version, resumed.EventContract.Version);
        Assert.Equal("payload-retained", resumed.GetPayload(Resume).Value);
        Assert.False(host.Probe.NextEventSeen);
        await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly List<Task<WorkflowStartResult<WorkflowInstanceHandle<string>>>> starts = [];
        private readonly string capacity;
        internal PrecommitFaultClock Fault { get; }
        internal FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        internal Probe Probe { get; } = new();
        internal Channel<bool> FailedGrant { get; } = Channel.CreateUnbounded<bool>();
        internal EphemeralWorkflowEngine Engine { get; }
        internal EphemeralWorkflowDefinitionRegistry Registry { get; }
        internal EphemeralWorkflowEventRouter Router { get; }
        internal InstanceExecutionLane Lane { get; }
        internal InMemoryInstanceRegistry Storage { get; } = new();

        internal Host(string capacity,
            Func<InstanceId, EphemeralResourceGrantStage, CancellationToken, ValueTask>? observed = null,
            Action<InstanceId>? enqueued = null,
            Func<InstanceId, EphemeralWorkKind, ValueTask>? completion = null)
        {
            this.capacity = capacity;
            services = new ServiceCollection().AddSingleton(Probe).AddTransient<A>().AddTransient<B>().BuildServiceProvider();
            Lane = new InstanceExecutionLane(onWorkItemEnqueued: enqueued);
            Engine = new EphemeralWorkflowEngine(Fault = new PrecommitFaultClock(Clock), new EphemeralWorkflowEngineOptions
            {
                StepThrottles = capacity == "throttle" ? new Dictionary<Type, int> { [typeof(A)] = 1, [typeof(B)] = 1 } : new Dictionary<Type, int>(),
                TransientPools = capacity == "pool" ? new Dictionary<string, int> { [Pool.Value] = 1 } : new Dictionary<string, int>(),
                GovernanceWaitStarting = () => FailedGrant.Writer.TryWrite(true),
                ResourceGrantObserved = observed,
                WorkCompletionPending = completion
            }, Storage, Lane, services);
            Registry = new EphemeralWorkflowDefinitionRegistry(Engine);
            Router = new EphemeralWorkflowEventRouter(Engine, Registry);
        }

        internal EphemeralWorkflowDefinition<string, string> Holder<TStep>() where TStep : IStep<State>
        {
            var step = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<string>(role => new State(role)).Then<TStep>();
            if (capacity == "pool") step = step.WithTransientPool(Pool);
            return step.End(state => state.Value.Value).Build();
        }
        internal Task<WorkflowStartResult<WorkflowInstanceHandle<string>>> Start(EphemeralWorkflowDefinition<string, string> definition, string role)
        {
            var task = Registry.Register(definition).GetHandleOrThrow()
                .StartOrGetAsync(role, StartIdempotencyKey.Create(Guid.NewGuid().ToString()), Token).AsTask();
            starts.Add(task);
            return task;
        }
        public async ValueTask DisposeAsync()
        {
            Probe.ReleaseA.TrySetResult(); Probe.ReleaseB.TrySetResult();
            foreach (var start in starts) await start.WaitAsync(Guard, CancellationToken.None);
            _ = await Engine.HostLifetime.StopAsync(Timeout.InfiniteTimeSpan, CancellationToken.None).AsTask().WaitAsync(Guard);
            Engine.Dispose(); services.Dispose();
        }
    }

    private sealed record Call(string Kind, string Role, EventEnvelope? Event);
    private sealed class Probe
    {
        internal ConcurrentQueue<Call> Calls { get; } = new();
        internal TaskCompletionSource HolderAEntered { get; } = Signal();
        internal TaskCompletionSource HolderBEntered { get; } = Signal();
        internal TaskCompletionSource ReleaseA { get; } = Signal();
        internal TaskCompletionSource ReleaseB { get; } = Signal();
        internal bool NextEventSeen;
        internal Call[] VictimCalls() => Calls.Where(call => call.Role == "victim").ToArray();
        internal async ValueTask<StepResult> Run(string kind, StepContext<State> context)
        {
            Calls.Enqueue(new Call(kind, context.State.Role, context.ResumedEvent));
            if (context.State.Role == "holder-a") { HolderAEntered.TrySetResult(); await ReleaseA.Task; }
            if (context.State.Role == "holder-b") { HolderBEntered.TrySetResult(); await ReleaseB.Task; }
            context.State.Value = context.ResumedEvent?.GetPayload(Resume).Value ?? "missing";
            return new StepResult.Completed();
        }
    }
    private sealed class A(Probe probe) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken) => probe.Run("A", context);
    }
    private sealed class B(Probe probe) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken) => probe.Run("B", context);
    }
    public sealed record Payload(string Value);
    public sealed class State(string role)
    {
        public string Role { get; set; } = role;
        public string Value { get; set; } = "initial";
    }
}
