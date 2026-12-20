using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Timers;

public sealed class EphemeralTimerTests
{
    [Fact]
    public async Task Delay_BeforeDueTime_RemainsWaiting()
    {
        var clock = NewClock();
        using var provider = CreateProvider(clock);
        var handle = Register(provider, DelayedDefinition(TimeSpan.FromMinutes(5)));
        var instance = await StartAsync(handle, "before-due");
        clock.Advance(TimeSpan.FromMinutes(4));

        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<TimerState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        state.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Delay_AfterDueTime_ContinuesExactlyOnce()
    {
        var clock = NewClock();
        using var provider = CreateProvider(clock);
        var handle = Register(provider, DelayedDefinition(TimeSpan.FromMinutes(5)));
        var instance = await StartAsync(handle, "after-due");
        clock.Advance(TimeSpan.FromMinutes(5));

        var (snapshot, state) = await WaitForStateAsync(
            instance,
            WorkflowInstanceStatus.Completed,
            candidate => candidate.Entries.Count == 1);
        clock.Advance(TimeSpan.FromMinutes(5));

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Entries.Should().Equal("after-delay");
    }

    [Fact]
    public async Task NestedSelectedDelay_AfterDueTime_ContinuesExactlyOnce()
    {
        var clock = NewClock();
        using var provider = CreateProvider(clock);
        var definition = Workflow.Ephemeral<TimerState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(_ => new TimerState())
            .If(
                _ => true,
                nested => nested
                    .Delay(TimeSpan.FromMinutes(5))
                    .Then<RecordingStep>())
            .End(snapshot => snapshot.Value.Entries.Count)
            .Build();
        var handle = Register(provider, definition);
        var instance = await StartAsync(handle, "nested-delay");
        clock.Advance(TimeSpan.FromMinutes(5));

        var (snapshot, state) = await WaitForStateAsync(
            instance,
            WorkflowInstanceStatus.Completed,
            candidate => candidate.Entries.Count == 1);
        clock.Advance(TimeSpan.FromMinutes(5));

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Entries.Should().Equal("after-delay");
    }

    [Fact]
    public async Task AutomaticTimerDispatch_WhenOneContinuationThrows_RetriesItAndPreservesLaterTimers()
    {
        var clock = NewClock();
        var fault = new PrecommitFaultClock(clock.TimeProvider);
        var gate = new ThrowOnceGate(fault);
        using var provider = CreateProvider(clock, fault);
        var engine = provider.GetRequiredService<EphemeralWorkflowEngine>();
        var retryingHandle = Register(provider, RetryingDelayedDefinition(TimeSpan.FromMinutes(5), gate));
        var laterHandle = Register(provider, DelayedDefinition(TimeSpan.FromMinutes(5)));
        var retrying = await StartAsync(retryingHandle, "retrying-timer");
        var later = await StartAsync(laterHandle, "later-timer");
        clock.Advance(TimeSpan.FromMinutes(5));
        await gate.FirstAttempt.WaitAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(
            () => !engine.IsTimerDispatching,
            "the failed automatic dispatch must release and rearm its due timers");
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await gate.SecondAttempt.WaitAsync(
            TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        (await retrying.WaitForOutputAsync(TestContext.Current.CancellationToken)).Should().Be(1);
        (await later.WaitForOutputAsync(TestContext.Current.CancellationToken)).Should().Be(1);

        var retryingState = await retrying.GetStateAsync<TimerState>(TestContext.Current.CancellationToken);
        var laterState = await later.GetStateAsync<TimerState>(TestContext.Current.CancellationToken);

        gate.Attempts.Should().Be(2);
        (await retrying.GetSnapshotAsync(TestContext.Current.CancellationToken))
            .Status.Should().Be(WorkflowInstanceStatus.Completed);
        (await later.GetSnapshotAsync(TestContext.Current.CancellationToken))
            .Status.Should().Be(WorkflowInstanceStatus.Completed);
        retryingState.Entries.Should().Equal("after-delay");
        laterState.Entries.Should().Equal("after-delay");
    }

    [Fact]
    public async Task AutomaticTimerDispatch_WithTerminalCancellation_DoesNotDuplicateDueContinuations()
    {
        const int instanceCount = 90;
        var clock = NewClock();
        using var provider = CreateProvider(clock);
        var handle = Register(provider, DelayedDefinition(TimeSpan.FromMinutes(5)));
        var instances = new WorkflowInstanceHandle[instanceCount];
        for (var index = 0; index < instances.Length; index++)
        {
            instances[index] = await StartAsync(handle, $"timer-race-{index}");
        }

        foreach (var instance in instances.Where((_, index) => index % 3 == 0))
        {
            (await instance.TerminateAsync(TestContext.Current.CancellationToken))
                .Should().Be(WorkflowTerminationStatus.Terminated);
        }

        clock.Advance(TimeSpan.FromMinutes(5));
        for (var index = 0; index < instances.Length; index++)
        {
            var expected = index % 3 == 0
                ? WorkflowInstanceStatus.Terminated
                : WorkflowInstanceStatus.Completed;
            var (snapshot, state) = await WaitForStateAsync(
                instances[index],
                expected,
                candidate => expected == WorkflowInstanceStatus.Terminated || candidate.Entries.Count == 1);
            if (index % 3 == 0)
            {
                snapshot.Status.Should().Be(WorkflowInstanceStatus.Terminated);
                state.Entries.Should().BeEmpty();
            }
            else
            {
                snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
                state.Entries.Should().Equal("after-delay");
            }
        }
    }

    private static async Task<(WorkflowInstanceSnapshot Snapshot, TimerState State)> WaitForStateAsync(
        WorkflowInstanceHandle instance,
        WorkflowInstanceStatus expected,
        Func<TimerState, bool> statePredicate)
    {
        for (var attempt = 0; attempt < 10_000; attempt++)
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
            var state = await instance.GetStateAsync<TimerState>(TestContext.Current.CancellationToken);
            if (snapshot.Status == expected && statePredicate(state))
            {
                return (snapshot, state);
            }

            await Task.Yield();
        }

        throw new InvalidOperationException(
            $"Instance '{instance.InstanceId}' did not publish '{expected}' with the expected state.");
    }

    [Fact]
    public async Task EarlyOneShotCallback_RearmsUntilUtcDeadlineWithoutAnotherWorkflow()
    {
        var clock = NewClock();
        var providerClock = new SkewedClock(clock);
        using var provider = CreateProvider(clock, providerClock);
        var handle = Register(provider, DelayedDefinition(TimeSpan.FromSeconds(1)));
        var instance = await StartAsync(handle, "early-one-shot");
        var token = TestContext.Current.CancellationToken;

        // The timer clock reaches one second just before the UTC deadline.
        providerClock.Lag = TimeSpan.FromTicks(1);
        clock.Advance(TimeSpan.FromSeconds(1));
        (await instance.GetSnapshotAsync(token)).Status.Should().Be(WorkflowInstanceStatus.Waiting);
        (await instance.GetStateAsync<TimerState>(token)).Entries.Should().BeEmpty();

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await instance.WaitForSettlementAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
        (await instance.WaitForOutputAsync(token)).Should().Be(1);
        clock.Advance(TimeSpan.FromSeconds(10));
        (await instance.GetStateAsync<TimerState>(token)).Entries.Should().Equal("after-delay");
    }

    private sealed class SkewedClock(Clock clock) : TimeProvider
    {
        public TimeSpan Lag { get; set; }
        public override DateTimeOffset GetUtcNow() => clock.Now - Lag;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            clock.TimeProvider.CreateTimer(callback, state, dueTime, period);
    }

    [Fact]
    public async Task Issue112_LongDelayRearmsUntilTheAbsoluteDeadline()
    {
        var clock = NewClock();
        using var provider = CreateProvider(clock);
        var delayed = Register(provider, DelayedDefinition(TimeSpan.FromDays(90)));
        var instance = await StartAsync(delayed, "trial");
        var ct = TestContext.Current.CancellationToken;
        clock.Advance(TimeSpan.FromDays(50));
        Assert.Equal(WorkflowInstanceStatus.Waiting, (await instance.GetSnapshotAsync(ct)).Status);
        clock.Advance(TimeSpan.FromDays(40));
        Assert.Equal(1, await instance.WaitForOutputAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
    }

    private static Clock NewClock() =>
        new(new DateTimeOffset(2026, 7, 2, 12, 0, 0, TimeSpan.Zero));

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition() && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
        {
            await Task.Factory.StartNew(
                static () => { },
                TestContext.Current.CancellationToken,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
        }

        condition().Should().BeTrue(because);
    }

    private static ServiceProvider CreateProvider(Clock clock, TimeProvider? overrideClock = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(overrideClock ?? clock.TimeProvider);
        services.AddTransient<RecordingStep>();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions
            {
                MaxConcurrentExecutionPathsPerInstance = 4,
                StepThrottles = []
            },
            TransientPools = []
        });
        return services.BuildServiceProvider();
    }

    private static EphemeralDefinitionHandle<string, int> Register(
        ServiceProvider provider,
        EphemeralWorkflowDefinition<string, int> definition) =>
        provider.GetRequiredService<IWorkflowDefinitionRegistry>()
            .Register(definition)
            .GetHandleOrThrow();

    private static async Task<WorkflowInstanceHandle<int>> StartAsync(
        EphemeralDefinitionHandle<string, int> handle,
        string idempotencyKey) =>
        (await handle.StartOrGetAsync(
            "start",
            StartIdempotencyKey.Create(idempotencyKey),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();

    private static EphemeralWorkflowDefinition<string, int> DelayedDefinition(
        TimeSpan delay) =>
        Workflow.Ephemeral<TimerState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(_ => new TimerState())
            .Delay(delay)
            .Then<RecordingStep>()
            .End(snapshot => snapshot.Value.Entries.Count)
            .Build();

    private static EphemeralWorkflowDefinition<string, int> RetryingDelayedDefinition(
        TimeSpan delay,
        ThrowOnceGate gate) =>
        Workflow.Ephemeral<TimerState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(_ => new TimerState())
            .Delay(delay)
            .If(
                _ => gate.Evaluate(),
                nested => nested.Then<RecordingStep>(),
                no => no.Delay(TimeSpan.FromSeconds(1)))
            .End(snapshot => snapshot.Value.Entries.Count)
            .Build();

    private sealed class TimerState
    {
        public List<string> Entries { get; set; } = [];
    }

    private sealed class RecordingStep : IStep<TimerState>
    {
        public ValueTask<StepResult> ExecuteAsync(
            StepContext<TimerState> context,
            CancellationToken cancellationToken)
        {
            context.State.Entries.Add("after-delay");
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class ThrowOnceGate(PrecommitFaultClock fault)
    {
        private int attempts;
        private readonly TaskCompletionSource firstAttempt =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource secondAttempt =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Attempts => Volatile.Read(ref attempts);
        internal Task FirstAttempt => firstAttempt.Task;
        internal Task SecondAttempt => secondAttempt.Task;

        internal bool Evaluate()
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                firstAttempt.TrySetResult();
                fault.FailNextRead();
                return false;
            }

            secondAttempt.TrySetResult();
            return true;
        }
    }
}
