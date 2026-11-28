using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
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
    private sealed class State { public int Value { get; set; } }
    private sealed record Entry(string Operation, int Attempt);
    private sealed class Recorder
    {
        internal ConcurrentQueue<Entry> Entries { get; } = new();
        internal TaskCompletionSource Entered { get; } = NewSignal();
        internal TaskCompletionSource Release { get; } = NewSignal();
        internal TaskCompletionSource Returned { get; } = NewSignal();
        internal bool LateRetry { get; init; }
        internal bool ThrowLate { get; init; }
        internal DateTimeOffset? ReturnedAt { get; set; }
    }
    private sealed class Body(Recorder recorder) : IStep<State>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            recorder.Entries.Enqueue(new(context.Execution.OperationId.ToString(), context.Execution.AttemptNumber));
            if (context.Execution.AttemptNumber == 1)
            {
                recorder.Entered.TrySetResult();
                // Deliberately ignore cancellation: logical timeout does not prove physical return.
                await recorder.Release.Task;
                recorder.ReturnedAt = context.TimeProvider.GetUtcNow();
                recorder.Returned.TrySetResult();
                if (recorder.ThrowLate) throw new IOException("D04 controlled late physical throw");
            }
            context.State.Value = context.Execution.AttemptNumber == 1 ? 99 : 42;
            return new StepResult.Completed();
        }
    }
    private sealed class HeldClock : TimeProvider
    {
        private long ticks = DateTimeOffset.UnixEpoch.AddYears(60).UtcTicks;
        internal TaskCompletionSource<Timer> Registered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Rearmed { get; } = NewSignal();
        internal int Notifications;
        internal void Set(DateTimeOffset time) => Interlocked.Exchange(ref ticks, time.UtcTicks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state, dueTime); Registered.TrySetResult(timer); return timer;
        }
        internal sealed class Timer(HeldClock clock, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            internal DateTimeOffset Due { get; private set; } = clock.GetUtcNow().Add(dueTime);
            private bool disposed;
            public bool Change(TimeSpan due, TimeSpan period)
            {
                if (disposed) return false;
                Due = clock.GetUtcNow().Add(due); clock.Rearmed.TrySetResult(); return true;
            }
            internal void Notify()
            {
                if (disposed) throw new InvalidOperationException("D04 cannot notify disposed timer");
                Interlocked.Increment(ref clock.Notifications); callback(state);
            }
            public void Dispose() => disposed = true;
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
        internal Harness(int attempts = 1, bool lateRetry = false, bool throwLate = false)
        {
            Recorder = new Recorder { LateRetry = lateRetry, ThrowLate = throwLate };
            Store = new DurableTestStore(Clock);
            Services = new ServiceCollection().AddSingleton(Recorder).AddTransient<Body>().BuildServiceProvider();
            Registry = new DurableDefinitionRegistry(int.MaxValue, Services, new Dictionary<Type, int> { [typeof(Body)] = 2 });
            Processor = new DurableCommandProcessor(Store);
            Runtime = new DurableWorkflowRuntime(Processor, Registry, Clock, new DurableDriverBudget(1, TimeSpan.FromMinutes(1)), projectionStore: Store);
            Definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State())
                .Then<Body>().WithStepTimeout(TimeoutBudget).WithRetry(attempts).End().Build();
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
                var fiber = (await Envelope(token)).Fibers.Single();
                if (fiber.AttemptInFlight)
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
            h.Clock.Set(due.AddTicks(-1)); timer.Notify();
            var observed = await Task.WhenAny(run, h.Clock.Rearmed.Task).WaitAsync(token);
            observed.Should().BeSameAs(h.Clock.Rearmed.Task, "[D04.early] an early timer hint must rearm before selecting/cancelling");
            (await h.History(token)).OfType<WorkflowStepFailedEvent>().Should().BeEmpty(); timer.Due.Should().Be(due);
            h.Clock.Set(due); timer.Notify(); await run; await h.Finish(token);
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
            (await h.Value(token)).Should().Be(42); h.Registry.StepThrottleSnapshots.Should().ContainSingle().Which.ActiveSlots.Should().Be(1);
            var checkpoint = (await h.Store.LoadCheckpointAsync(h.Id, token)).Value;
            var history = await h.History(token); history.OfType<WorkflowCompletedEvent>().Should().ContainSingle();
            h.Recorder.Release.TrySetResult(); await h.Recorder.Returned.Task.WaitAsync(token);
            while (h.Registry.StepThrottleSnapshots.Single().ActiveSlots != 0) await Task.Delay(1, token);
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
}
