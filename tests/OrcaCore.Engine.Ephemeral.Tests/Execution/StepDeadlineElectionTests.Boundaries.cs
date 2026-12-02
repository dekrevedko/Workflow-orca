using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Engine.Ephemeral.Execution;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Execution;

public sealed partial class StepDeadlineElectionTests
{
    public static IEnumerable<object[]> ObservationCases()
    {
        foreach (var shape in new[] { "root", "branch", "item" })
        foreach (var ticks in new[] { 9_999_999L, 10_000_000L, 10_000_001L })
        foreach (var outcome in new[] { "success", "returned", "thrown" })
        foreach (var asynchronous in new[] { false, true })
            yield return [shape, ticks, outcome, asynchronous];
    }

    [Theory]
    [MemberData(nameof(ObservationCases))]
    public async Task SuppressedTimer_ObservationAloneElectsCauseAndPublication(
        string shape, long ticks, string outcome, bool asynchronous)
    {
        var clock = new FakeTimeProvider();
        var deferred = new DeferredTimerClock(clock);
        var probe = new ObservationProbe(clock, ticks, outcome, asynchronous);
        using var services = new ServiceCollection().AddSingleton(probe).AddSingleton<ObservationStep>().BuildServiceProvider();
        using var engine = new EphemeralWorkflowEngine(deferred, new EphemeralWorkflowEngineOptions(), services);
        var definition = BuildObservedDefinition(shape, probe);
        var registered = new EphemeralWorkflowDefinitionRegistry(engine).Register(definition).GetHandleOrThrow();
        var pending = registered.StartOrGetAsync(17, StartIdempotencyKey.Create("isolated-observation"), TestContext.Current.CancellationToken).AsTask();
        WorkflowInstanceHandle<int>? handle = null;
        try
        {
            await probe.Entered.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
            if (asynchronous)
            {
                clock.Advance(TimeSpan.FromTicks(ticks));
                probe.Release.TrySetResult();
            }
            handle = (await pending.WaitAsync(Guard, TestContext.Current.CancellationToken)).GetHandleOrThrow();
            var timely = ticks < TimeSpan.TicksPerSecond;
            if (timely && outcome == "success")
            {
                Assert.Equal(99, await handle.WaitForOutputAsync(TestContext.Current.CancellationToken));
                Assert.Equal(99, (await handle.GetStateAsync<State>(TestContext.Current.CancellationToken)).Value);
                Assert.Equal(1, probe.Downstream);
                Assert.Equal(shape == "root" ? 0 : 1, probe.Returns);
                Assert.Equal(shape == "root" ? 0 : 1, probe.Merges);
            }
            else
            {
                var unavailable = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () =>
                    await handle.WaitForOutputAsync(TestContext.Current.CancellationToken));
                Assert.Equal(timely ? "APP-AE-FAILED" : "WF-STEP-TIMEOUT", unavailable.Failure!.Code);
                if (timely) Assert.Same(probe.Error, unavailable.InnerException);
                else Assert.Null(unavailable.InnerException);
                Assert.Equal(17, (await handle.GetStateAsync<State>(TestContext.Current.CancellationToken)).Value);
                Assert.Equal(0, probe.Downstream);
                Assert.Equal(0, probe.Returns);
                Assert.Equal(0, probe.Merges);
                AssertOccurrence(shape, unavailable.Failure);
                Assert.Equal(shape switch
                {
                    "branch" => "workflow:$/n:00000001/parallel:00000000/n:00000000",
                    "item" => "workflow:$/n:00000001/foreach:body/n:00000000",
                    _ => "workflow:$/n:00000001"
                }, unavailable.Failure.AuthoredLocation.Value);
            }
            Assert.NotNull(probe.OperationId);
            Assert.Equal(1, probe.Ordinal);
            Assert.Equal(0, deferred.Callbacks);
        }
        finally
        {
            probe.Release.TrySetResult();
            handle ??= (await pending.WaitAsync(Guard, TestContext.Current.CancellationToken)).GetHandleOrThrow();
            await handle.WaitForSettlementAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Guard, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    public async Task CompletedWrapper_IsJudgedAtFallbackObservationNotTaskCompletion(bool cancelled, int lateTicks)
    {
        var clock = new FakeTimeProvider();
        var deadline = clock.GetUtcNow().AddSeconds(1);
        var dispatches = 0;
        var decision = new StepAttemptDecision(clock, deadline, () => dispatches++);
        clock.Advance(TimeSpan.FromTicks(TimeSpan.TicksPerSecond - 1));
        Task wrapper = cancelled ? Task.FromCanceled(new CancellationToken(true)) : Task.FromException(new IOException("losing wrapper"));
        clock.Advance(TimeSpan.FromTicks(1 + lateTicks));
        try
        {
            Assert.False(await decision.WaitForResultAsync(wrapper).WaitAsync(Guard, TestContext.Current.CancellationToken));
            Assert.Equal(1, dispatches);
        }
        finally { await Assert.ThrowsAnyAsync<Exception>(() => wrapper); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimerHeldHook_AllowsBusinessLoserToFinishWithoutPublishing(bool throws)
    {
        var clock = new FakeTimeProvider();
        using var releaseHook = new ManualResetEventSlim();
        var enteredHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatches = 0;
        var decision = new StepAttemptDecision(clock, clock.GetUtcNow(), () =>
        {
            Interlocked.Increment(ref dispatches);
            enteredHook.TrySetResult();
            Assert.True(releaseHook.Wait(Guard));
        });
        var timer = Task.Run(() => decision.OnTimer(), TestContext.Current.CancellationToken);
        Task<bool>? consumer = null;
        try
        {
            await enteredHook.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
            var physical = decision.ObserveAsync(() => throws
                ? Task.FromException<int>(new IOException("late business failure")) : Task.FromResult(99));
            Assert.Equal(throws ? 0 : 99, await physical.WaitAsync(Guard, TestContext.Current.CancellationToken));
            consumer = decision.WaitForResultAsync(physical);
            Assert.False(consumer.IsCompleted);
            Assert.Equal(1, dispatches);
        }
        finally { releaseHook.Set(); await timer.WaitAsync(Guard, TestContext.Current.CancellationToken); }
        Assert.False(await consumer!.WaitAsync(Guard, TestContext.Current.CancellationToken));
        Assert.Equal(1, dispatches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusinessElector_CannotFinishItsPhysicalTaskBeforeItsOwnTimeoutHook(bool throws)
    {
        var clock = new FakeTimeProvider();
        using var releaseHook = new ManualResetEventSlim();
        var enteredHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completeBody = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new StepAttemptDecision(clock, clock.GetUtcNow().AddSeconds(1), () =>
        {
            enteredHook.TrySetResult();
            Assert.True(releaseHook.Wait(Guard));
        });
        var physical = decision.ObserveAsync(() => completeBody.Task);
        var consumer = decision.WaitForResultAsync(physical);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            if (throws) completeBody.SetException(new IOException("business observed at equality"));
            else completeBody.SetResult(99);
            await enteredHook.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
            Assert.False(physical.IsCompleted);
            Assert.False(consumer.IsCompleted);
        }
        finally { releaseHook.Set(); }
        Assert.False(await consumer.WaitAsync(Guard, TestContext.Current.CancellationToken));
        Assert.Equal(throws ? 0 : 99, await physical.WaitAsync(Guard, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("branch")]
    [InlineData("item")]
    public async Task TimelyChildMarker_SurvivesExpiredTimerBeforePhysicalWrapperCompletes(string shape)
    {
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ObservationProbe(clock, 0, "success", false);
        using var services = new ServiceCollection().AddSingleton(probe).AddSingleton<ObservationStep>().BuildServiceProvider();
        using var engine = new EphemeralWorkflowEngine(clock, new EphemeralWorkflowEngineOptions
        {
            WorkCompletionPending = (_, kind) =>
            {
                if (kind != EphemeralWorkKind.PhysicalAttempt) return ValueTask.CompletedTask;
                entered.TrySetResult();
                return new ValueTask(release.Task);
            }
        }, services);
        var registered = new EphemeralWorkflowDefinitionRegistry(engine).Register(BuildObservedDefinition(shape, probe)).GetHandleOrThrow();
        var pending = registered.StartOrGetAsync(17, StartIdempotencyKey.Create("child-marker"), TestContext.Current.CancellationToken).AsTask();
        try
        {
            await entered.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.False(pending.IsCompleted);
        }
        finally { release.TrySetResult(); }
        var handle = (await pending.WaitAsync(Guard, TestContext.Current.CancellationToken)).GetHandleOrThrow();
        Assert.Equal(99, await handle.WaitForOutputAsync(TestContext.Current.CancellationToken));
        Assert.Equal(99, (await handle.GetStateAsync<State>(TestContext.Current.CancellationToken)).Value);
        Assert.Equal(1, probe.Merges);
        await handle.WaitForSettlementAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Guard, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task BackwardUtc_RearmsEarlyTimerAgainstOriginalAbsoluteDeadline()
    {
        var clock = new ManualUtcClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var engine = new EphemeralWorkflowEngine(clock);
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v => new State(v))
            .Then(async _ => { entered.TrySetResult(); await release.Task; })
            .WithStepTimeout(TimeSpan.FromSeconds(1)).End(s => s.Value.Value).Build();
        var registered = new EphemeralWorkflowDefinitionRegistry(engine).Register(definition).GetHandleOrThrow();
        var pending = registered.StartOrGetAsync(17, StartIdempotencyKey.Create("utc-backwards"), TestContext.Current.CancellationToken).AsTask();
        WorkflowInstanceHandle<int>? handle = null;
        try
        {
            await entered.Task.WaitAsync(Guard, TestContext.Current.CancellationToken);
            var deadline = clock.Utc.AddSeconds(1);
            var timer = Assert.Single(clock.Timers, t => t.Due == TimeSpan.FromSeconds(1));
            clock.Utc = clock.Utc.AddSeconds(-2);
            timer.Fire();
            Assert.Equal(TimeSpan.FromSeconds(3), timer.Due);
            Assert.False(pending.IsCompleted);
            clock.Utc = deadline;
            timer.Fire();
            handle = (await pending.WaitAsync(Guard, TestContext.Current.CancellationToken)).GetHandleOrThrow();
            var unavailable = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () =>
                await handle.WaitForOutputAsync(TestContext.Current.CancellationToken));
            Assert.Equal("WF-STEP-TIMEOUT", unavailable.Failure!.Code);
            Assert.Null(unavailable.InnerException);
            Assert.False(handle.WaitForSettlementAsync(TestContext.Current.CancellationToken).IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            handle ??= (await pending.WaitAsync(Guard, TestContext.Current.CancellationToken)).GetHandleOrThrow();
            await handle.WaitForSettlementAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Guard, TestContext.Current.CancellationToken);
        }
    }

    private static EphemeralWorkflowDefinition<int, int> BuildObservedDefinition(string shape, ObservationProbe probe)
    {
        ValueTask Next(StepContext<State> _) { probe.Downstream++; return ValueTask.CompletedTask; }
        int Return(ReadOnlyStateSnapshot<State> state) { probe.Returns++; return state.Value.Value; }
        State Merge(int result) { probe.Merges++; return new State(result); }
        var root = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v => new State(v));
        var body = shape switch
        {
            "branch" => root.Parallel<int>(branches => branches.Branch<State>(AuthoredBranchId.Create("observed"),
                    parent => parent.Value, branch => branch.Then<ObservationStep>().WithStepTimeout(TimeSpan.FromSeconds(1)).Then(Next).Return(Return)))
                .WhenAll((_, results) => Merge(results.Single().Result)),
            "item" => root.ForEach<int, State, int>(_ => [17], ForEachOptions.Create(1), item => new State(item.Item),
                    branch => branch.Then<ObservationStep>().WithStepTimeout(TimeSpan.FromSeconds(1)).Then(Next).Return(Return))
                .WhenAll((_, results) => Merge(results.Single().Result)),
            _ => root.Then<ObservationStep>().WithStepTimeout(TimeSpan.FromSeconds(1)).Then(Next)
        };
        return body.End(s => s.Value.Value).Build();
    }

    private static void AssertOccurrence(string shape, WorkflowFailure failure)
    {
        if (shape == "root") Assert.IsType<FailureOccurrence.Root>(failure.Occurrence);
        else if (shape == "branch") Assert.Equal(AuthoredBranchId.Create("observed"), Assert.IsType<FailureOccurrence.Branch>(failure.Occurrence).BranchId);
        else Assert.Equal(0, Assert.IsType<FailureOccurrence.Item>(failure.Occurrence).Index);
    }

    private sealed class ObservationProbe(FakeTimeProvider clock, long ticks, string outcome, bool asynchronous)
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal BoundaryFailure Error { get; } = new();
        internal StepOperationId? OperationId;
        internal int Ordinal, Downstream, Returns, Merges;
        internal async ValueTask<StepResult> Execute(StepContext<State> context)
        {
            OperationId = context.Execution.OperationId;
            Ordinal = context.Execution.AttemptNumber;
            Entered.TrySetResult();
            if (asynchronous) await Release.Task;
            else clock.Advance(TimeSpan.FromTicks(ticks));
            context.ReplaceState(new State(99));
            return outcome switch
            {
                "returned" => new StepResult.Failed(Error),
                "thrown" => throw Error,
                _ => new StepResult.Completed()
            };
        }
    }

    private sealed class ObservationStep(ObservationProbe probe) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken) => probe.Execute(context);
    }
    private sealed class BoundaryFailure() : OrcaCoreException("APP-AE-FAILED", "original observed failure");

    private sealed class ManualUtcClock : TimeProvider
    {
        internal DateTimeOffset Utc = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        internal List<ManualTimer> Timers { get; } = [];
        public override DateTimeOffset GetUtcNow() => Utc;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            Timers.Add(timer);
            return timer;
        }
        internal sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            internal TimeSpan Due = dueTime;
            private bool disposed;
            internal void Fire() { Assert.False(disposed); callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) { if (disposed) return false; Due = dueTime; return true; }
            public void Dispose() => disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
