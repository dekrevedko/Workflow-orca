using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Building;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Tests.Support;
using Xunit;
using DurableEvent = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableStepOutcomeConformanceTests
{
    private static readonly TimeSpan TimeoutBudget = TimeSpan.FromSeconds(10);
    private sealed class State
    {
        private int value;
        private Action? beforeRead;
        public int Value { get { Interlocked.Exchange(ref beforeRead, null)?.Invoke(); return value; } set => this.value = value; }
        internal void BeforeCapture(Action action) => beforeRead = action;
    }
    private sealed record Entry(string Operation, int Attempt);
    private sealed class Recorder
    {
        internal ConcurrentQueue<Entry> Entries { get; } = new();
        internal TaskCompletionSource Entered { get; } = NewSignal();
        internal TaskCompletionSource Release { get; } = NewSignal();
        internal TaskCompletionSource Returned { get; } = NewSignal();
        internal TaskCompletionSource<Exception?> LateTokenUse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool LateRetry { get; init; }
        internal bool ThrowLate { get; init; }
        internal DateTimeOffset? ReturnedAt { get; set; }
        internal Action? BeforeCapture { get; set; }
        internal string? Outcome { get; set; }
        internal bool Cooperative { get; set; }
        internal int Cancellations;
    }
    private sealed class Body(Recorder recorder) : IStep<State>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            using var cancellation = token.Register(() => Interlocked.Increment(ref recorder.Cancellations));
            recorder.Entries.Enqueue(new(context.Execution.OperationId.ToString(), context.Execution.AttemptNumber));
            if (context.Execution.AttemptNumber == 1)
            {
                recorder.Entered.TrySetResult();
                // Deliberately ignore cancellation: logical timeout does not prove physical return.
                if (recorder.Cooperative) await recorder.Release.Task.WaitAsync(token);
                else await recorder.Release.Task;
                if (recorder.LateRetry)
                {
                    try { _ = token.WaitHandle.WaitOne(0); recorder.LateTokenUse.TrySetResult(null); }
                    catch (Exception error) { recorder.LateTokenUse.TrySetResult(error); }
                }
                recorder.ReturnedAt = context.TimeProvider.GetUtcNow();
                recorder.Returned.TrySetResult();
                if (recorder.ThrowLate) throw new IOException("D04 controlled late physical throw");
            }
            context.State.Value = context.Execution.AttemptNumber == 1 ? 99 : 42;
            if (recorder.BeforeCapture is { } capture) context.State.BeforeCapture(capture);
            if (recorder.Outcome == "throw") throw new IOException("D04 authored exception");
            if (recorder.Outcome == "failure") return new StepResult.Failed(new WorkflowLifecycleException("D04 authored failure"));
            return new StepResult.Completed();
        }
    }
    private sealed class HeldClock : TimeProvider
    {
        private long ticks = DateTimeOffset.UnixEpoch.AddYears(60).UtcTicks;
        internal TaskCompletionSource<Timer> Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Notifications;
        internal bool QuiescentDispose;
        internal DateTimeOffset? RollbackAtInitialArm;
        private readonly ConcurrentQueue<DateTimeOffset> initialReads = new();
        internal void Set(DateTimeOffset time) => Interlocked.Exchange(ref ticks, time.UtcTicks);
        public override DateTimeOffset GetUtcNow() => initialReads.TryDequeue(out var next) ? next : new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state, dueTime);
            if (RollbackAtInitialArm is { } boundary)
            {
                Set(boundary.AddTicks(-1)); initialReads.Enqueue(boundary); initialReads.Enqueue(boundary.AddTicks(-1));
            }
            Registered.TrySetResult(timer); return timer;
        }
        internal sealed class Timer(HeldClock clock, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            internal DateTimeOffset Due { get; private set; } = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : clock.GetUtcNow().Add(dueTime);
            internal int ChangeCount;
            private TaskCompletionSource? nextChange;
            internal Task ObserveNextChange() { nextChange = NewSignal(); return nextChange.Task; }
            private bool disposed;
            private Task? heldCallback;
            private readonly ManualResetEventSlim releaseCallback = new();
            internal TaskCompletionSource CallbackEntered { get; } = NewSignal();
            internal bool DisposeWouldBlock { get; private set; }
            internal void StartHeldCallback()
            {
                heldCallback = Task.Factory.StartNew(() =>
                {
                    CallbackEntered.TrySetResult(); releaseCallback.Wait(); callback(state);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            internal Task JoinCallback() => heldCallback ?? Task.CompletedTask;
            public bool Change(TimeSpan due, TimeSpan period)
            {
                if (disposed) return false;
                Due = due == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : clock.GetUtcNow().Add(due);
                Interlocked.Increment(ref ChangeCount); nextChange?.TrySetResult(); return true;
            }
            internal void Notify()
            {
                if (disposed) throw new InvalidOperationException("D04 cannot notify disposed timer");
                Interlocked.Increment(ref clock.Notifications); callback(state);
            }
            public void Dispose()
            {
                disposed = true;
                if (clock.QuiescentDispose && heldCallback is not null)
                {
                    releaseCallback.Set();
                    DisposeWouldBlock = !heldCallback.Wait(TimeSpan.FromSeconds(2));
                }
            }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
    private sealed class Harness : IDisposable
    {
        internal readonly HeldClock Clock = new();
        internal readonly Recorder Recorder;
        internal readonly DurableTestStore Store;
        internal readonly ServiceProvider Services;
        internal readonly DurableDefinitionRegistry Registry;
        internal readonly DurableWorkflowRuntime Runtime;
        internal readonly DurableCommandProcessor Processor;
        internal readonly DurableWorkflowDefinition<string> Definition;
        internal InstanceId Id { get; private set; } = null!;
        internal Harness(int attempts = 1, bool lateRetry = false, bool throwLate = false, string area = "root", bool lateFactory = false)
        {
            Recorder = new Recorder { LateRetry = lateRetry, ThrowLate = throwLate };
            Store = new DurableTestStore(Clock);
            Services = new ServiceCollection().AddSingleton(Recorder).AddTransient<Body>(_ =>
            {
                if (lateFactory) { Clock.Set(Clock.GetUtcNow().Add(TimeoutBudget).AddTicks(1)); throw new IOException("D04 late factory"); }
                return new Body(Recorder);
            }).BuildServiceProvider();
            Registry = new DurableDefinitionRegistry(int.MaxValue, Services, new Dictionary<Type, int> { [typeof(Body)] = 2 });
            Processor = new DurableCommandProcessor(Store);
            Runtime = new DurableWorkflowRuntime(Processor, Registry, Clock, new DurableDriverBudget(1, TimeSpan.FromMinutes(1)), projectionStore: Store);
            var root = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
            Definition = area switch
            {
                "root" => root.Then<Body>().WithStepTimeout(TimeoutBudget).WithRetry(attempts).End().Build(),
                "branch" => root.Parallel<int>(branches => branches.Branch(AuthoredBranchId.Create("one"), _ => new State(),
                    branch => branch.Then<Body>().WithStepTimeout(TimeoutBudget).WithRetry(attempts).Return(state => state.Value.Value)))
                    .WhenAll((_, values) => new State { Value = values.Single().Result }).End().Build(),
                "item" => root.ForEach<int, State, int>(_ => [1], ForEachOptions.Create(1), _ => new State(),
                    item => item.Then<Body>().WithStepTimeout(TimeoutBudget).WithRetry(attempts).Return(state => state.Value.Value))
                    .WhenAll((_, values) => new State { Value = values.Single().Result }).End().Build(),
                _ => throw new ArgumentException("Unknown D04 area")
            };
            Runtime.RegisterDefinition(Definition);
        }
        internal async Task Admit(CancellationToken token)
        {
            var input = DurableStartInput.Capture("input");
            var start = await new DurableStartService(Processor).StartOrGetAsync(new StartOrGetRequest(Guid.NewGuid().ToString(),
                Definition.DefinitionId, Definition.DefinitionVersion, Definition.DefinitionFingerprint.Value,
                input.Fingerprint.Value, input.Payload, Clock.GetUtcNow()), token);
            Id = start.InstanceId!;
            for (var i = 0; i < 8; i++)
            {
                await Runtime.DriveAsync(Id, DurableDriveMode.Required, token);
                var fiber = (await Envelope(token)).Fibers.SingleOrDefault(f => f.AttemptInFlight);
                if (fiber is not null)
                {
                    fiber.TimeoutDeadline.Should().NotBeNull(); fiber.RetryAttempt.Should().Be(1);
                    fiber.LogicalOperationKey.Should().NotBeNullOrEmpty(); Recorder.Entries.Should().BeEmpty(); return;
                }
            }
            throw new InvalidOperationException("D04 real timed admission was not reached");
        }
        internal Task<DurableSegmentResult> Drive(CancellationToken token) => Runtime.DriveAsync(Id, DurableDriveMode.Required, token);
        internal async Task<DurableExecutionEnvelopeV2> Envelope(CancellationToken token) =>
            DurableExecutionEnvelopeV2.Deserialize((await Store.LoadCheckpointAsync(Id, token)).Value.Payload);
        internal Task<IReadOnlyList<DurableEvent>> History(CancellationToken token) => Store.LoadTailAsync(new WorkflowStreamId(Id), StreamVersion.Empty, token);
        internal async Task<int> Value(CancellationToken token)
        {
            using var json = JsonDocument.Parse((await Envelope(token)).StatePayload); return json.RootElement.GetProperty("Value").GetInt32();
        }
        internal async Task Finish(CancellationToken token)
        {
            for (var i = 0; i < 12; i++)
            {
                var status = (await Store.GetAsync(Id, token)).Value.Status;
                if (status is WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Failed) return;
                await Drive(token);
            }
            throw new InvalidOperationException("D04 terminal checkpoint not reached");
        }
        public void Dispose() { Recorder.Release.TrySetResult(); Services.Dispose(); Store.Dispose(); }
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30)); return deadline;
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    public async Task ExpiredBeforeFirstDispatch_UsesPersistedOrdinal(int ticks, int attempts)
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness(attempts);
        await h.Admit(token); var original = (await h.Envelope(token)).Fibers.Single();
        h.Clock.Set(original.TimeoutDeadline!.Value.AddTicks(ticks)); h.Recorder.Release.TrySetResult();
        await h.Drive(token);
        if (ticks == 0)
        {
            h.Recorder.Entries.Should().BeEmpty("[D04.pre-entry] expired ordinal one must never physically dispatch");
            if (attempts == 2)
            {
                for (var i = 0; i < 6 && !(await h.Envelope(token)).Fibers.Single().AttemptInFlight; i++) await h.Drive(token);
                var retry = (await h.Envelope(token)).Fibers.Single();
                retry.RetryAttempt.Should().Be(2); retry.LogicalOperationKey.Should().Be(original.LogicalOperationKey);
                retry.TimeoutDeadline.Should().Be(h.Clock.GetUtcNow().Add(TimeoutBudget));
                h.Recorder.Entries.Should().BeEmpty();
            }
        }
        await h.Finish(token);
        var history = await h.History(token);
        if (ticks == 0 && attempts == 1)
        {
            history.OfType<WorkflowStepFailedEvent>().Should().ContainSingle().Which.ErrorSummary.Should().Contain("WF-STEP-TIMEOUT");
            (await h.Value(token)).Should().Be(0);
        }
        else
        {
            h.Recorder.Entries.Should().ContainSingle().Which.Should().Be(new Entry(original.LogicalOperationKey!, ticks == 0 ? 2 : 1));
            history.OfType<WorkflowStepCompletedEvent>().Should().ContainSingle();
            (await h.Value(token)).Should().Be(ticks == 0 ? 42 : 99);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task DelayedTimerCallback_UsesAbsoluteDeadlineAtResult(int ticks)
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness();
        await h.Admit(token); var due = (await h.Envelope(token)).Fibers.Single().TimeoutDeadline!.Value;
        var run = h.Drive(token);
        try
        {
            await h.Recorder.Entered.Task.WaitAsync(token); await h.Clock.Registered.Task.WaitAsync(token);
            h.Clock.Set(due.AddTicks(ticks)); h.Recorder.Release.TrySetResult();
            await run; await h.Finish(token);
            h.Recorder.ReturnedAt.Should().Be(due.AddTicks(ticks)); h.Clock.Notifications.Should().Be(0);
            (await h.Value(token)).Should().Be(ticks < 0 ? 99 : 0, "[D04.absolute] timer delivery delay cannot extend result authority");
            var history = await h.History(token);
            history.OfType<WorkflowStepCompletedEvent>().Should().HaveCount(ticks < 0 ? 1 : 0);
            if (ticks >= 0) history.OfType<WorkflowStepFailedEvent>().Should().ContainSingle().Which.ErrorSummary.Should().Contain("WF-STEP-TIMEOUT");
        }
        finally { h.Recorder.Release.TrySetResult(); await run; }
    }

    [Fact]
    public async Task EarlyTimerNotification_RearmsOriginalDeadline()
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness();
        await h.Admit(token); var due = (await h.Envelope(token)).Fibers.Single().TimeoutDeadline!.Value;
        var run = h.Drive(token);
        try
        {
            await h.Recorder.Entered.Task.WaitAsync(token); var timer = await h.Clock.Registered.Task.WaitAsync(token);
            var changes = timer.ChangeCount; var rearmed = timer.ObserveNextChange();
            h.Clock.Set(due.AddTicks(-1)); timer.Notify();
            rearmed.IsCompleted.Should().BeTrue("[D04.early] the notification must synchronously schedule the remaining original deadline");
            var observed = await Task.WhenAny(run, rearmed).WaitAsync(token);
            observed.Should().BeSameAs(rearmed, "[D04.early] an early timer hint must rearm before selecting/cancelling");
            timer.ChangeCount.Should().Be(changes + 1); h.Recorder.Cancellations.Should().Be(0);
            (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().BeEmpty(); timer.Due.Should().Be(due);
            h.Clock.Set(due); timer.Notify(); await run; await h.Finish(token);
            while (h.Recorder.Cancellations == 0) await Task.Delay(TimeSpan.FromMilliseconds(1), TimeProvider.System, token);
            h.Recorder.Cancellations.Should().Be(1);
            (await h.Value(token)).Should().Be(0);
            (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().ContainSingle().Which.ErrorSummary.Should().Contain("WF-STEP-TIMEOUT");
        }
        finally { h.Recorder.Release.TrySetResult(); await run; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LatePhysicalReturn_AfterCommittedRetryCannotChangeWinner(bool throwLate)
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness(2, true, throwLate);
        await h.Admit(token); var original = (await h.Envelope(token)).Fibers.Single();
        var run = h.Drive(token);
        try
        {
            await h.Recorder.Entered.Task.WaitAsync(token); var timer = await h.Clock.Registered.Task.WaitAsync(token);
            h.Clock.Set(original.TimeoutDeadline!.Value); timer.Notify(); await run;
            await h.Finish(token);
            (await h.Value(token)).Should().Be(42); h.Registry.StepThrottleSnapshots.Should().ContainSingle().Which.ActiveSlots.Should().Be(1, "[D04.physical-slot] a timed-out physical body still owns its local slot");
            var checkpoint = (await h.Store.LoadCheckpointAsync(h.Id, token)).Value;
            var history = await h.History(token); history.OfType<WorkflowCompletedEvent>().Should().ContainSingle();
            h.Recorder.Release.TrySetResult(); await h.Recorder.Returned.Task.WaitAsync(token);
            (await h.Recorder.LateTokenUse.Task.WaitAsync(token)).Should().BeNull(
                "[D04.physical-token] the issued cancellation token remains usable until its physical author invocation returns");
            while (h.Registry.StepThrottleSnapshots.Single().ActiveSlots != 0) await Task.Delay(TimeSpan.FromMilliseconds(1), TimeProvider.System, token);
            var after = (await h.Store.LoadCheckpointAsync(h.Id, token)).Value;
            after.StreamVersion.Should().Be(checkpoint.StreamVersion); after.Payload.Should().Equal(checkpoint.Payload,
                "[D04.late] physically settled loser cannot publish late bytes");
            (await h.History(token)).Select(e => e.EventId).Should().Equal(history.Select(e => e.EventId));
            h.Recorder.Entries.Should().HaveCount(2).And.OnlyContain(e => e.Operation == original.LogicalOperationKey);
            h.Recorder.Entries.Select(e => e.Attempt).Should().Equal(1, 2);
        }
        finally { h.Recorder.Release.TrySetResult(); await run; }
    }

    [Fact]
    public async Task TimelySelectedResult_SurvivesDelayedAppendOnSameClock()
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness();
        await h.Admit(token); var due = (await h.Envelope(token)).Fibers.Single().TimeoutDeadline!.Value;
        var entered = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = NewSignal();
        h.Store.BeforeAppend = async (batch, ct) =>
        {
            if (batch.Events.Any(e => e is WorkflowStepCompletedEvent)) { entered.TrySetResult(batch); await release.Task.WaitAsync(ct); }
        };
        var run = h.Drive(token);
        try
        {
            await h.Recorder.Entered.Task.WaitAsync(token); h.Clock.Set(due.AddTicks(-1)); h.Recorder.Release.TrySetResult();
            var batch = await entered.Task.WaitAsync(token); batch.Events.OfType<WorkflowStepCompletedEvent>().Should().ContainSingle();
            h.Clock.Set(due.AddTicks(1)); release.TrySetResult(); await run; await h.Finish(token);
            (await h.Value(token)).Should().Be(99, "[D04.selected] later storage latency cannot overturn a selected timely result");
            (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().BeEmpty();
        }
        finally { h.Recorder.Release.TrySetResult(); release.TrySetResult(); await run; }
    }
    [Theory]
    [InlineData("root")]
    [InlineData("branch")]
    [InlineData("item")]
    public async Task TimelyBusinessReturn_SurvivesCaptureCrossingDeadline(string area)
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness(area: area);
        await h.Admit(token); var due = (await h.Envelope(token)).Fibers.Single(f => f.AttemptInFlight).TimeoutDeadline!.Value;
        var captureEntered = NewSignal(); using var releaseCapture = new ManualResetEventSlim();
        h.Recorder.BeforeCapture = () => { captureEntered.TrySetResult(); releaseCapture.Wait(token); };
        var run = h.Drive(token);
        try
        {
            await h.Recorder.Entered.Task.WaitAsync(token); var timer = await h.Clock.Registered.Task.WaitAsync(token);
            h.Clock.Set(due.AddTicks(-1)); h.Recorder.Release.TrySetResult(); await captureEntered.Task.WaitAsync(token);
            h.Clock.Set(due.AddTicks(1)); timer.Notify(); releaseCapture.Set(); await run; await h.Finish(token);
            (await h.Value(token)).Should().Be(99, "[D04.capture] a timely elected business return survives slower value capture");
            h.Recorder.Cancellations.Should().Be(0);
            (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().BeEmpty();
        }
        finally { h.Recorder.Release.TrySetResult(); releaseCapture.Set(); await run; }
    }

    [Theory]
    [InlineData("failure", -1)]
    [InlineData("failure", 0)]
    [InlineData("failure", 1)]
    [InlineData("throw", -1)]
    [InlineData("throw", 0)]
    [InlineData("throw", 1)]
    public async Task BusinessFailureObservation_UsesSameAbsoluteBoundary(string outcome, int ticks)
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness();
        h.Recorder.Outcome = outcome; await h.Admit(token);
        var due = (await h.Envelope(token)).Fibers.Single().TimeoutDeadline!.Value;
        var run = h.Drive(token);
        try
        {
            await h.Recorder.Entered.Task.WaitAsync(token); h.Clock.Set(due.AddTicks(ticks)); h.Recorder.Release.TrySetResult();
            await run; await h.Finish(token);
            (await h.Value(token)).Should().Be(0);
            var failure = (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().ContainSingle().Which;
            failure.ErrorSummary.Should().Contain(ticks < 0 ? "D04 authored" : "WF-STEP-TIMEOUT",
                "[D04.failure-boundary] returned failures and throws obey the same election boundary");
        }
        finally { h.Recorder.Release.TrySetResult(); await run; }
    }

    [Fact]
    public async Task LateFactoryFailure_UsesDeadlineFallbackWithoutDispatch()
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness(lateFactory: true);
        await h.Admit(token); await h.Drive(token); await h.Finish(token);
        h.Recorder.Entries.Should().BeEmpty();
        (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().ContainSingle().Which.ErrorSummary
            .Should().Contain("WF-STEP-TIMEOUT", "[D04.prefix] pre-invocation failure must use the same absolute fallback election");
    }

    [Theory]
    [InlineData("root", false)]
    [InlineData("root", true)]
    [InlineData("branch", false)]
    [InlineData("branch", true)]
    [InlineData("item", false)]
    [InlineData("item", true)]
    public async Task RequestedCancellation_IsNotAnEligibleDeadlineRetry(string area, bool byOperator)
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness(2, area: area);
        h.Recorder.Cooperative = true; await h.Admit(token); using var host = new CancellationTokenSource();
        var run = h.Runtime.DriveAsync(h.Id, DurableDriveMode.Required, host.Token);
        try
        {
            await h.Recorder.Entered.Task.WaitAsync(token);
            h.Clock.Set((await h.Envelope(token)).Fibers.Single(f => f.AttemptInFlight).TimeoutDeadline!.Value.AddTicks(1));
            if (byOperator)
            {
                await h.Processor.ProcessAsync(new CancelWorkflowCommand { CommandId = CommandId.New(), InstanceId = h.Id,
                    RequestedAt = h.Clock.GetUtcNow() }, token);
                await run;
                (await h.Store.GetAsync(h.Id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.Cancelled, "[D04.cancel] operator cancellation cannot become a retry timeout");
            }
            else
            {
                host.Cancel(); Func<Task> cancelled = async () => await run;
                await cancelled.Should().ThrowAsync<OperationCanceledException>("[D04.cancel] a requested host cancellation must retain its classification");
            }
            h.Recorder.Entries.Should().ContainSingle().Which.Attempt.Should().Be(1);
            (await h.Envelope(token)).Fibers.Should().OnlyContain(f => f.RetryAttempt <= 1,
                "[D04.cancel] requested cancellation must not commit a policy retry ordinal");
            (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().BeEmpty();
        }
        finally { h.Recorder.Release.TrySetResult(); try { await run; } catch (OperationCanceledException) { } }
    }

    [Fact]
    public async Task TimerCleanup_DoesNotHoldOwnershipWhileQuiescingCallback()
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness();
        h.Clock.QuiescentDispose = true; await h.Admit(token);
        var run = h.Drive(token); HeldClock.Timer? timer = null;
        try
        {
            await h.Recorder.Entered.Task.WaitAsync(token); timer = await h.Clock.Registered.Task.WaitAsync(token);
            timer.StartHeldCallback(); await timer.CallbackEntered.Task.WaitAsync(token);
            h.Recorder.Release.TrySetResult(); await run;
            await timer.JoinCallback().WaitAsync(token);
            timer.DisposeWouldBlock.Should().BeFalse("[D04.timer.dispose] callback quiescence cannot wait on the cleanup ownership lock");
            await h.Finish(token); (await h.Value(token)).Should().Be(99);
        }
        finally { h.Recorder.Release.TrySetResult(); await run; if (timer is not null) await timer.JoinCallback().WaitAsync(token); }
    }

    [Fact]
    public async Task InitialTimerArm_ClockRollbackCannotLeavePendingAttemptDisarmed()
    {
        using var deadline = Deadline(); var token = deadline.Token; using var h = new Harness();
        await h.Admit(token); h.Clock.RollbackAtInitialArm = (await h.Envelope(token)).Fibers.Single().TimeoutDeadline!.Value;
        var run = h.Drive(token);
        try
        {
            await Task.WhenAny(run, h.Recorder.Entered.Task).WaitAsync(token);
            h.Recorder.Entries.Should().BeEmpty("[D04.timer.arm] the initial deadline observation must select timeout before any rollback can leave it pending and disarmed");
            await run; await h.Finish(token);
            (await h.Store.GetAsync(h.Id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.Failed);
            (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().ContainSingle().Which.ErrorSummary.Should().Contain("WF-STEP-TIMEOUT");
        }
        finally { h.Recorder.Release.TrySetResult(); await run; }
    }

}
