using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using OrcaCore.Core.Building;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Tests.Support;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableOwnerElectionTests
{
    [Theory]
    [InlineData(5, "terminate", WorkflowInstanceStatus.Terminated)]
    [InlineData(5, "untimed", WorkflowInstanceStatus.Terminated)]
    [InlineData(6, "terminate", WorkflowInstanceStatus.TimedOut)]
    [InlineData(6, "recover", WorkflowInstanceStatus.TimedOut)]
    [InlineData(6, "notify", WorkflowInstanceStatus.TimedOut)]
    [InlineData(5, "return", WorkflowInstanceStatus.Cancelled)]
    [Trait("AC", "AC-649")]
    public async Task PendingRollbackPreservesWorkflowDeadlineAndPhysicalSlot(
        int stopAt, string action, WorkflowInstanceStatus expected)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        watchdog.CancelAfter(TimeSpan.FromSeconds(20));
        var token = watchdog.Token;
        var clock = new Clock();
        using var store = new DurableTestStore(clock);
        using var synchronousPrefix = new ManualResetEventSlim();
        var step = new BlockedStep { Prefix = action == "untimed" ? synchronousPrefix : null, Watchdog = token };
        await using var services = new ServiceCollection().AddSingleton(step).BuildServiceProvider();
        var registry = new DurableDefinitionRegistry(int.MaxValue, services, new Dictionary<Type, int> { [typeof(BlockedStep)] = 1 });
        var processor = new DurableCommandProcessor(store);
        var runtime = new DurableWorkflowRuntime(processor, registry, clock, projectionStore: store);
        var builder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n);
        var definition = action == "untimed" ? builder.Then<BlockedStep>().End().Build() :
            builder.CompleteWithin(TimeSpan.FromSeconds(6))
                .Then<BlockedStep>().WithStepTimeout(TimeSpan.FromSeconds(5)).WithRetry(2).End().Build();
        runtime.RegisterDefinition(definition);
        var input = DurableStartInput.Capture(1);
        var id = (await new DurableStartService(processor).StartOrGetAsync(new StartOrGetRequest(
            "deadline", definition.DefinitionId, definition.DefinitionVersion, definition.DefinitionFingerprint.Value,
            input.Fingerprint.Value, input.Payload, clock.GetUtcNow()), token)).InstanceId!;
        var run = runtime.DriveAsync(id, DurableDriveMode.Opportunistic, token);
        try
        {
            await step.Entered.Task.WaitAsync(token);
            clock.At(4);
            await processor.ProcessAsync(new CancelWorkflowCommand
            {
                CommandId = CommandId.New(), InstanceId = id, RequestedAt = clock.GetUtcNow()
            }, token);
            await step.Cancelled.Task.WaitAsync(token);
            clock.At(5);
            if (action != "untimed")
            {
                clock.Notify();
                Assert.Equal(TimeSpan.FromSeconds(1), clock.Due);
            }
            Assert.False(run.IsCompleted);
            await runtime.DriveAsync(id, DurableDriveMode.Required, token);
            Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await store.GetAsync(id, token)).Value.Status);
            clock.At(stopAt);
            switch (action)
            {
                case "untimed":
                case "terminate":
                    var result = await processor.ProcessAsync(new TerminateWorkflowCommand
                    {
                        CommandId = CommandId.New(), InstanceId = id, RequestedAt = clock.GetUtcNow()
                    }, token);
                    Assert.Equal(expected == WorkflowInstanceStatus.Terminated ? DurableLifecycleDisposition.Terminated :
                        DurableLifecycleDisposition.AlreadyTerminal, result.LifecycleDisposition);
                    break;
                case "recover":
                    await runtime.DriveAsync(id, DurableDriveMode.Required, token);
                    break;
                case "notify":
                    clock.Notify();
                    break;
                case "return":
                    step.Release.TrySetResult();
                    break;
            }
            await run.WaitAsync(token);
            Assert.Equal(expected, (await store.GetAsync(id, token)).Value.Status);
            if (action != "return")
                Assert.Equal(1, Assert.Single(registry.StepThrottleSnapshots).ActiveSlots);
        }
        finally
        {
            synchronousPrefix.Set();
            step.Release.TrySetResult();
            await run.WaitAsync(token);
        }

        while (Assert.Single(registry.StepThrottleSnapshots).ActiveSlots != 0)
        {
            token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
        var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        Assert.Equal(expected, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
        Assert.Empty(history.OfType<WorkflowStepFailedEvent>());
        Assert.Equal(1, step.Entries);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(0, true)]
    [Trait("AC", "AC-653")]
    [Trait("AC", "AC-649")]
    public async Task ACommittedRetryCanBeCancelledOrAdmittedOnlyAfterCapacityIsReserved(int delay, bool stop)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        watchdog.CancelAfter(TimeSpan.FromSeconds(20));
        var token = watchdog.Token;
        var clock = new Clock();
        var worker = new Clock();
        worker.At(120);
        var step = new BlockedStep();
        var registrations = new ServiceCollection();
        registrations.AddSingleton<TimeProvider>(clock);
        registrations.AddOrcaCoreInMemoryDurableProvider();
        await using var services = registrations.AddSingleton(step).BuildServiceProvider();
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var snapshots = services.GetRequiredService<IWorkflowProjectionStore>();
        var registry = new DurableDefinitionRegistry(int.MaxValue, services, new Dictionary<Type, int> { [typeof(BlockedStep)] = 1 });
        var processor = new DurableCommandProcessor(store) { DeadlineClock = TimeProvider.System };
        var runtime = new DurableWorkflowRuntime(processor, registry, worker, projectionStore: snapshots);
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<BlockedStep>().WithStepTimeout(TimeSpan.FromSeconds(3))
            .WithRetry(2, TimeSpan.FromSeconds(delay)).End().Build();
        runtime.RegisterDefinition(definition);
        var input = DurableStartInput.Capture(1);
        var id = (await new DurableStartService(processor).StartOrGetAsync(new StartOrGetRequest(
            "retry", definition.DefinitionId, definition.DefinitionVersion, definition.DefinitionFingerprint.Value,
            input.Fingerprint.Value, input.Payload, clock.GetUtcNow()), token)).InstanceId!;
        async Task<DurableExecutionEnvelopeV2> Checkpoint() =>
            DurableExecutionEnvelopeV2.Deserialize((await store.LoadCheckpointAsync(id, token)).Value.Payload);
        var run = runtime.DriveAsync(id, DurableDriveMode.Opportunistic, token);
        try
        {
            await step.Entered.Task.WaitAsync(token);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(3), Assert.Single((await Checkpoint()).Fibers).TimeoutDeadline);
            clock.At(2);
            worker.Notify();
            Assert.Equal(TimeSpan.FromSeconds(1), worker.Due);
            Assert.False(step.Cancelled.Task.IsCompleted);
            clock.At(4);
            worker.Notify();
            await step.Cancelled.Task.WaitAsync(token);
            if (delay > 0)
            {
                await run.WaitAsync(token);
                var pending = Assert.Single((await Checkpoint()).Fibers);
                Assert.Equal(2, pending.RetryAttempt);
                Assert.Null(pending.TimeoutDeadline);
                Assert.False(pending.AttemptInFlight);
                var wake = Assert.Single((await store.LoadCheckpointAsync(id, token)).Value.RuntimeState.ActiveTimers);
                Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(5), wake.FireAt);
                var recovered = new DurableCommandProcessor(store) { DeadlineClock = TimeProvider.System };
                if (stop)
                {
                    await CancelPendingAsync(recovered);
                    return;
                }
                worker.At(-100);
                var replacement = new DurableWorkflowRuntime(recovered, registry, worker, projectionStore: snapshots);
                var early = await recovered.ProcessAsync(new FireTimerCommand
                {
                    CommandId = CommandId.New(), InstanceId = id, TimerId = wake.TimerId,
                    RequestedAt = DateTimeOffset.UnixEpoch.AddHours(2)
                }, token);
                Assert.Equal(DurableCommandOutcome.Conflict, early.Outcome);
                clock.At(5);
                await recovered.ProcessAsync(new FireTimerCommand
                {
                    CommandId = CommandId.New(), InstanceId = id, TimerId = wake.TimerId, RequestedAt = clock.GetUtcNow()
                }, token);
                run = replacement.DriveAsync(id, DurableDriveMode.Opportunistic, token);
            }
            while (Assert.Single(registry.StepThrottleSnapshots).WaitDepth != 1)
            {
                Assert.False(run.IsCompleted);
                token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            var blocked = Assert.Single((await Checkpoint()).Fibers);
            Assert.Equal(2, blocked.RetryAttempt);
            Assert.Null(blocked.TimeoutDeadline);
            Assert.False(blocked.AttemptInFlight);
            Assert.Equal(1, step.Entries);
            if (stop)
            {
                await CancelPendingAsync(processor);
                return;
            }
            clock.At(20);
            step.Release.TrySetResult();
            await step.Retried.Task.WaitAsync(token);
            var admitted = Assert.Single((await Checkpoint()).Fibers);
            Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(23), admitted.TimeoutDeadline);
            Assert.True(admitted.AttemptInFlight);
            Assert.Equal(blocked.LogicalOperationKey, admitted.LogicalOperationKey);
            Assert.Equal(2, step.Entries);
        }
        finally
        {
            step.Release.TrySetResult();
            step.FinishRetry.TrySetResult();
            await run.WaitAsync(token);
            await processor.Runtime.DrainPhysicalAsync(token);
        }
        Assert.Equal(WorkflowInstanceStatus.Completed, (await snapshots.GetAsync(id, token)).Value.Status);

        async Task CancelPendingAsync(DurableCommandProcessor controller)
        {
            await controller.ProcessAsync(new CancelWorkflowCommand
            {
                CommandId = CommandId.New(), InstanceId = id, RequestedAt = clock.GetUtcNow()
            }, token);
            await run.WaitAsync(token);
            Assert.Equal(WorkflowInstanceStatus.Cancelled, (await snapshots.GetAsync(id, token)).Value.Status);
            Assert.Equal(1, step.Entries);
            Assert.Equal(1, Assert.Single(registry.StepThrottleSnapshots).ActiveSlots);
            Assert.Empty((await store.LoadCheckpointAsync(id, token)).Value.RuntimeState.ActiveTimers);
        }
    }

    [Fact]
    [Trait("AC", "AC-649")]
    [Trait("AC", "DR-AC-033")]
    public async Task RolloverKeepsTheOriginalWorkflowWakeAndAnEarlyDeliveryDoesNotConsumeIt()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock();
        using var store = new DurableTestStore(clock);
        var registry = new DurableDefinitionRegistry();
        var processor = new DurableCommandProcessor(store) { DeadlineClock = clock };
        var runtime = new DurableWorkflowRuntime(processor, registry, clock, projectionStore: store);
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).CompleteWithin(TimeSpan.FromSeconds(6))
            .ContinueAsNew(state => state.Value + 1).Build();
        runtime.RegisterDefinition(definition);
        var input = DurableStartInput.Capture(1);
        var id = (await new DurableStartService(processor).StartOrGetAsync(new StartOrGetRequest(
            "rollover", definition.DefinitionId, definition.DefinitionVersion, definition.DefinitionFingerprint.Value,
            input.Fingerprint.Value, input.Payload, clock.GetUtcNow()), token)).InstanceId!;
        await runtime.DriveAsync(id, DurableDriveMode.Required, token);
        var wake = Assert.Single((await store.LoadCheckpointAsync(id, token)).Value.RuntimeState.ActiveTimers);
        clock.At(4);
        Assert.Equal(DurableSegmentOutcome.ContinuedAsNew,
            (await runtime.DriveAsync(id, DurableDriveMode.Required, token)).Outcome);
        var after = (await store.LoadCheckpointAsync(id, token)).Value;
        Assert.Equal(wake, Assert.Single(after.RuntimeState.ActiveTimers));
        var envelope = DurableExecutionEnvelopeV2.Deserialize(after.Payload);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(6), envelope.WorkflowDeadline);
        Assert.Equal(1, envelope.ContinueAsNewGeneration);
        Assert.Equal(envelope.ContinueAsNewGeneration, after.ContinueAsNewGeneration);
        Assert.Equal(definition.DefinitionVersion, envelope.PlanBinding.DefinitionVersion);
        Assert.Equal(definition.DefinitionFingerprint.Value, envelope.PlanBinding.PlanFingerprint);
        Assert.Equal(DurableStartInput.Capture(2).Payload.Payload, envelope.StatePayload);
        Assert.Equal(envelope.RootFiberId, Assert.Single(envelope.Fibers).FiberId);
        Assert.Empty(envelope.Scopes);
        var rollover = Assert.Single((await store.LoadTailAsync(new(id), StreamVersion.Empty, token))
            .OfType<WorkflowContinuedAsNewEvent>());
        Assert.Equal(rollover.Generation, envelope.ContinueAsNewGeneration);
        Assert.Equal(rollover.PreviousStreamVersion.Value + 1, after.StreamVersion.Value);
        var delivery = new FireTimerCommand
        {
            CommandId = CommandId.New(), InstanceId = id, TimerId = wake.TimerId, RequestedAt = wake.FireAt
        };
        Assert.Equal(DurableCommandOutcome.Conflict, (await processor.ProcessAsync(delivery, token)).Outcome);
        clock.At(6);
        var replacement = new DurableCommandProcessor(store) { DeadlineClock = clock };
        Assert.Equal(DurableCommandOutcome.Committed, (await replacement.ProcessAsync(delivery, token)).Outcome);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, (await store.GetAsync(id, token)).Value.Status);
        Assert.Empty((await store.LoadCheckpointAsync(id, token)).Value.RuntimeState.ActiveTimers);
        var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        Assert.Single(history.OfType<WorkflowContinuedAsNewEvent>());
        Assert.Single(history.OfType<WorkflowTerminalEvent>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-649")]
    public async Task OutputSelectorHasNoGrantAndCannotDelayAStop(bool expire)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        watchdog.CancelAfter(TimeSpan.FromSeconds(15));
        var token = watchdog.Token;
        var clock = new Clock();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddOrcaCoreInMemoryDurableProvider();
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkflowEventStore>();
        var snapshots = provider.GetRequiredService<IWorkflowProjectionStore>();
        var processor = new DurableCommandProcessor(store) { DeadlineClock = TimeProvider.System };
        var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(), clock, projectionStore: snapshots);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        InstanceId? target = null;
        int Select(int value)
        {
            entered.TrySetResult(DurableInstanceOwner.For(target!) is not null);
            release.Wait(token);
            return value;
        }
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).CompleteWithin(TimeSpan.FromSeconds(6))
            .End(state => Select(state.Value)).Build();
        runtime.RegisterDefinition(definition);
        var input = DurableStartInput.Capture(1);
        var id = (await new DurableStartService(processor).StartOrGetAsync(new StartOrGetRequest(
            "selector", definition.DefinitionId, definition.DefinitionVersion, definition.DefinitionFingerprint.Value,
            input.Fingerprint.Value, input.Payload, clock.GetUtcNow()), token)).InstanceId!;
        target = id;
        var run = Task.Run(() => runtime.DriveAsync(id, DurableDriveMode.Opportunistic, token), token);
        try
        {
            Assert.False(await entered.Task.WaitAsync(token));
            if (expire)
            {
                clock.At(6);
                clock.Notify();
            }
            else
            {
                await processor.ProcessAsync(new TerminateWorkflowCommand
                {
                    CommandId = CommandId.New(), InstanceId = id, RequestedAt = clock.GetUtcNow()
                }, token);
            }
            await run.WaitAsync(token);
            var expected = expire ? WorkflowInstanceStatus.TimedOut : WorkflowInstanceStatus.Terminated;
            Assert.Equal(expected, (await snapshots.GetAsync(id, token)).Value.Status);
            Assert.False(release.IsSet);
            Assert.False(processor.Runtime.DrainPhysicalAsync(token).IsCompleted);
        }
        finally
        {
            release.Set();
            await run.WaitAsync(token);
            await processor.Runtime.DrainPhysicalAsync(token);
        }
        var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
        Assert.Single(history.OfType<WorkflowTerminalEvent>());
        Assert.Empty(history.OfType<WorkflowCompletedEvent>());
    }

    private sealed class Clock : TimeProvider
    {
        private int seconds;
        private Action? notify;
        internal TimeSpan Due { get; private set; }
        internal void Notify() => (notify ?? throw new InvalidOperationException("Missing deadline wake."))();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            notify = () => callback(state);
            Due = dueTime;
            return new Timer(this);
        }

        private sealed class Timer(Clock clock) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) { clock.Due = dueTime; return true; }
            public void Dispose() => clock.notify = null;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
        internal void At(int value) => Volatile.Write(ref seconds, value);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Volatile.Read(ref seconds));
    }

    private sealed class BlockedStep : IStep<int>
    {
        internal ManualResetEventSlim? Prefix { get; init; }
        internal CancellationToken Watchdog { get; init; }
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FinishRetry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Entries;

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref Entries) > 1)
            {
                Retried.TrySetResult();
                await FinishRetry.Task;
                return new StepResult.Completed();
            }
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            Entered.TrySetResult();
            Prefix?.Wait(Watchdog);
            await Release.Task;
            return new StepResult.Completed();
        }
    }
}
