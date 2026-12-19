using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Ownership;

public sealed class OwnerBoundaryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Guard = Seconds(5);
    private static readonly CorrelationId Key = CorrelationId.Create("order");
    private static readonly WorkflowEventContract Ready = WorkflowEventContract.Create(
        EventName.Create("ready"), new EventContractVersion(1));
    private static TimeSpan Seconds(int seconds) => TimeSpan.FromSeconds(seconds);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static WorkflowInboundEvent Event(InstanceId id, CorrelationId key, TimeProvider clock) =>
        WorkflowInboundEvent.Create(Ready, EventId.Create(key.Value), key, null, clock.GetUtcNow(),
            new WorkflowEventRoute.Direct(id));

    [Theory]
    [InlineData("delay")]
    [InlineData("wait")]
    [InlineData("deadline")]
    [InlineData("retry")]
    public async Task UtcRollbackWhileDueWorkIsQueuedRearmsTheSamePosition(string kind)
    {
        var clock = new ShiftClock();
        var busy = Signal();
        var queued = Signal();
        var release = Signal();
        var track = false;
        var lane = new InstanceExecutionLane(onWorkItemEnqueued: _ =>
        {
            if (Volatile.Read(ref track)) queued.TrySetResult();
        });
        using var engine = new EphemeralWorkflowEngine(clock, new InMemoryInstanceRegistry(), lane);
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        var calls = 0;
        var root = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x);
        var definition = kind switch
        {
            "deadline" => root.CompleteWithin(Seconds(5)).Wait(Ready, _ => Key),
            "wait" => root.Wait(Ready, _ => Key, Seconds(5)),
            "retry" => root.Then(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1) throw new IOException();
                return ValueTask.CompletedTask;
            }).WithRetry(2, Seconds(5)),
            _ => root.Delay(Seconds(5))
        };
        var registered = registry.Register(definition.End(s => s.Value).Build()).GetHandleOrThrow();
        var handle = (await registered.StartOrGetAsync(1, StartIdempotencyKey.Create(kind), Token)).GetHandleOrThrow();
        var output = handle.WaitForOutputAsync(Token).AsTask();
        var hold = lane.RunAsync(handle.InstanceId, _ => { busy.TrySetResult(); return release.Task; }, Token);
        try
        {
            await busy.Task.WaitAsync(Guard, Token);
            Volatile.Write(ref track, true);
            clock.Advance(Seconds(5));
            await queued.Task.WaitAsync(Guard, Token);
            clock.StepBack();
        }
        finally
        {
            release.TrySetResult();
            await hold.WaitAsync(Guard, Token);
        }
        Assert.Same(clock.Rearmed.Task, await Task.WhenAny(clock.Rearmed.Task, output).WaitAsync(Guard, Token));
        Assert.False(output.IsCompleted);
        if (kind == "retry") Assert.Equal(1, Volatile.Read(ref calls));
        clock.Advance(Seconds(1));
        if (kind is "wait" or "deadline")
        {
            var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => output.WaitAsync(Guard, Token));
            Assert.Equal(kind == "wait" ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.TimedOut, error.Status);
        }
        else Assert.Equal(1, await output.WaitAsync(Guard, Token));
        if (kind == "retry") Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkflowExpiryPrecedesOrdinaryWaitWork(bool routeFirst)
    {
        var clock = new ShiftClock(holdCallbacks: true);
        using var engine = new EphemeralWorkflowEngine(clock);
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        var router = new EphemeralWorkflowEventRouter(engine, registry);
        var registered = registry.Register(Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x).CompleteWithin(Seconds(5)).Wait(Ready, _ => Key, Seconds(4))
            .End(s => s.Value).Build()).GetHandleOrThrow();
        var handle = (await registered.StartOrGetAsync(1, StartIdempotencyKey.Create("wait"), Token)).GetHandleOrThrow();
        clock.Advance(Seconds(5));
        if (routeFirst)
        {
            var result = await router.RouteAsync(Event(handle.InstanceId, Key, clock), Token);
            Assert.Equal(EphemeralEventRouteStatus.InstanceTerminal, result.Status);
            Assert.Equal(0, router.AcceptedEntryCount(handle.InstanceId));
        }
        else await engine.FireDueTimersAsync(Token);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, (await handle.GetSnapshotAsync(Token)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopFencesAnUnacceptedInvocationBeforeItsPhysicalReturn(bool selector)
    {
        var entered = Signal();
        var fenced = Signal();
        using var release = new ManualResetEventSlim();
        using var engine = new EphemeralWorkflowEngine(new FakeTimeProvider());
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        engine.InstanceCommitted += id =>
        {
            if (engine.TryGetFacadeInstance(id, out var live) && live!.Lifetime.IsTerminal &&
                !live.Lifetime.IsAccepted && live.GetPublishedSnapshot().Status == WorkflowInstanceStatus.Terminated)
                fenced.TrySetResult();
        };
        void Block()
        {
            entered.TrySetResult();
            if (!release.Wait(Seconds(15), Token)) throw new TimeoutException();
        }
        var root = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x);
        var definition = selector
            ? root.End(s => { Block(); return s.Value; }).Build()
            : root.Then(_ => { Block(); return ValueTask.CompletedTask; }).End(s => s.Value).Build();
        var registered = registry.Register(definition).GetHandleOrThrow();
        var start = registered.StartOrGetAsync(1, StartIdempotencyKey.Create("stop"), Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(Guard, Token);
            Assert.IsType<EphemeralHostShutdownResult.Incomplete>(await engine.HostLifetime.StopAsync(TimeSpan.Zero, Token));
            await fenced.Task.WaitAsync(Guard, Token);
            Assert.False(start.IsCompleted);
        }
        finally
        {
            release.Set();
        }
        await Assert.ThrowsAsync<EphemeralHostStoppingException>(() => start.WaitAsync(Guard, Token));
        Assert.IsType<EphemeralHostShutdownResult.Completed>(await engine.HostLifetime.StopAsync(Guard, Token));
    }

    [Fact]
    public async Task AuthoredSelfRoutingIsRejectedBeforeAdmissionAndExternalDeliveryStillSucceeds()
    {
        var clock = new FakeTimeProvider();
        using var engine = new EphemeralWorkflowEngine(clock);
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        var router = new EphemeralWorkflowEventRouter(engine, registry);
        var other = CorrelationId.Create("other");
        Exception? error = null;
        var definition = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x).Parallel<int>(branches => branches
                .Branch<int>(AuthoredBranchId.Create("a"), s => s.Value, branch =>
                    branch.Wait(Ready, _ => Key).Then(async ctx =>
                    {
                        var next = Event(ctx.Execution.WorkflowInstanceId, other, clock);
                        error = await Record.ExceptionAsync(() =>
                            router.RouteAsync(next, Token).AsTask().WaitAsync(Seconds(2), Token));
                    }).Return(s => s.Value))
                .Branch<int>(AuthoredBranchId.Create("b"), s => s.Value, branch =>
                    branch.Wait(Ready, _ => other).Return(s => s.Value)))
            .WhenAll((s, _) => s.Value).End(s => s.Value).Build();
        var registered = registry.Register(definition).GetHandleOrThrow();
        var handle = (await registered.StartOrGetAsync(1, StartIdempotencyKey.Create("cycle"), Token)).GetHandleOrThrow();
        var a = await router.RouteAsync(Event(handle.InstanceId, Key, clock), Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, a.Status);
        Assert.IsType<WorkflowRoutingException>(error);
        var b = await router.RouteAsync(Event(handle.InstanceId, other, clock), Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(EphemeralEventRouteStatus.Accepted, b.Status);
        Assert.Equal(1, await handle.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
    }

    private sealed class ShiftClock(bool holdCallbacks = false) : TimeProvider
    {
        private readonly FakeTimeProvider inner = new();
        private long lagTicks;
        internal TaskCompletionSource Rearmed { get; } = Signal();
        internal void StepBack() => Interlocked.Exchange(ref lagTicks, Seconds(1).Ticks);
        internal void Advance(TimeSpan elapsed) => inner.Advance(elapsed);
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow().AddTicks(-Interlocked.Read(ref lagTicks));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(s => { if (!holdCallbacks) callback(s); }, state, dueTime, period);
            Observe(dueTime);
            return new Timer(this, timer);
        }

        private void Observe(TimeSpan due)
        {
            if (Interlocked.Read(ref lagTicks) != 0 && due == Seconds(1)) Rearmed.TrySetResult();
        }

        private sealed class Timer(ShiftClock clock, ITimer timer) : ITimer
        {
            public void Dispose() => timer.Dispose();
            public ValueTask DisposeAsync() => timer.DisposeAsync();
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var changed = timer.Change(dueTime, period);
                if (changed) clock.Observe(dueTime);
                return changed;
            }
        }
    }
}
