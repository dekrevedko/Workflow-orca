using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Execution;

public sealed class ContinuationCommitTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(2));
    private static readonly CorrelationId Key = CorrelationId.Create("e06-key");
    private static readonly WorkflowEventContract Ready = WorkflowEventContract.Create(
        EventName.Create("e06-ready"), new EventContractVersion(2));
    private static readonly WorkflowEventContract<Payload> TypedReady = WorkflowEventContract<Payload>.Create(
        Ready.EventName, Ready.Version);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Trait("AC", "AC-639")]
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ResumedMetadata_PreservesOptionalCauseAndOneUseVisibility(bool dynamicWait, bool typed, bool withCause)
    {
        await using var host = new Host();
        EventEnvelope? observed = null;
        var nextWasClear = false;
        var root = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role, Typed = typed });
        root = dynamicWait ? root.Then<DynamicWaitStep>() : root.Wait(typed ? TypedReady : Ready, _ => Key);
        var definition = root.Then(context => { observed = context.ResumedEvent; return ValueTask.CompletedTask; })
            .Then(context => { nextWasClear = context.ResumedEvent is null; return ValueTask.CompletedTask; })
            .End().Build();
        var instance = await host.Start(definition, "subject");
        var id = EventId.Create("resumed-event");
        var cause = withCause ? EventId.Create("prior-cause") : null;
        var payload = new Payload("fixed-payload", ["original"]);
        var route = new WorkflowEventRoute.Direct(instance.InstanceId);
        WorkflowInboundEvent inbound = typed
            ? WorkflowInboundEvent<Payload>.Create(TypedReady, id, Key, cause, Now, route, payload)
            : WorkflowInboundEvent.Create(Ready, id, Key, cause, Now, route);
        (await host.Router.RouteAsync(inbound, Token)).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        observed.Should().NotBeNull();
        observed!.EventId.Should().Be(id);
        observed.EventContract.Should().Be(typed ? TypedReady : Ready);
        observed.EventContract.GetType().Should().Be(typed ? typeof(WorkflowEventContract<Payload>) : typeof(WorkflowEventContract));
        observed.CorrelationId.Should().Be(Key);
        observed.OccurredAt.Should().Be(Now.ToUniversalTime());
        observed.OccurredAt.Offset.Should().Be(TimeSpan.Zero);
        observed.CausationEventId.Should().Be(cause);
        if (typed)
        {
            var copy = observed.GetPayload(TypedReady);
            copy.Values.Add("local");
            observed.GetPayload(TypedReady).Values.Should().Equal("original");
            copy.Text.Should().Be("fixed-payload");
            payload.Values.Should().Equal("original");
        }
        else Assert.Throws<InvalidOperationException>(() => observed.GetPayload(TypedReady));
        nextWasClear.Should().BeTrue();
        (await instance.GetSnapshotAsync(Token)).Status.Should().Be(WorkflowInstanceStatus.Completed);
        await instance.WaitForSettlementAsync(Token);
    }

    [Trait("AC", "AC-639")]
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task SequentialDuplicate_ChangedCauseCannotConsumeTheSuccessor(int pair)
    {
        var (firstCause, changedCause) = pair switch
        {
            0 => ((string?)null, "cause-a"),
            1 => ("cause-a", (string?)null),
            2 => ("cause-a", "cause-b"),
            3 => ("\uD800", "\uD801"),
            _ => ("cause\npart-a", "cause\npart-b")
        };
        await using var host = new Host();
        var calls = 0;
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role })
            .Wait(Ready, _ => Key).Then(_ => { calls++; return ValueTask.CompletedTask; })
            .Wait(Ready, _ => Key).Then(_ => { calls++; return ValueTask.CompletedTask; })
            .End().Build();
        var instance = await host.Start(definition, "duplicates");
        WorkflowInboundEvent Event(string id, string? cause) => WorkflowInboundEvent.Create(Ready,
            EventId.Create(id), Key, cause is null ? null : EventId.Create(cause), Now,
            new WorkflowEventRoute.Direct(instance.InstanceId));
        var first = Event("repeat", firstCause);
        (await host.Router.RouteAsync(first, Token)).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        var successor = (await instance.GetSnapshotAsync(Token)).ActiveWaits.Should().ContainSingle().Which;
        (await host.Router.RouteAsync(first, Token)).Status.Should().Be(EphemeralEventRouteStatus.Duplicate);
        var changed = await host.Router.RouteAsync(Event("repeat", changedCause), Token);
        var stillWaiting = await instance.GetSnapshotAsync(Token);
        calls.Should().Be(1);
        stillWaiting.ActiveWaits.Should().ContainSingle().Which.WaitId.Should().Be(successor.WaitId);
        (await host.Router.RouteAsync(Event("fresh", changedCause), Token)).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        calls.Should().Be(2);
        await instance.WaitForSettlementAsync(Token);
        changed.Status.Should().Be(EphemeralEventRouteStatus.EventConflict);
    }

    [Fact]
    public async Task ConcurrentDuplicateAndConflict_AreClassifiedBeforeTheSuccessorCanConsumeThem()
    {
        await using var host = new Host();
        var entered = Signal();
        var resume = Signal();
        var calls = 0;
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role })
            .Wait(Ready, _ => Key).Then(async _ =>
            {
                calls++;
                entered.TrySetResult();
                await resume.Task.WaitAsync(Guard, Token);
            })
            .Wait(Ready, _ => Key).Then(_ => { calls++; return ValueTask.CompletedTask; })
            .End().Build();
        var instance = await host.Start(definition, "concurrent-duplicates");
        WorkflowInboundEvent Event(string id, EventId? cause = null) =>
            WorkflowInboundEvent.Create(Ready, EventId.Create(id), Key, cause, Now,
                new WorkflowEventRoute.Direct(instance.InstanceId));
        var first = host.Router.RouteAsync(Event("one"), Token).AsTask();
        await entered.Task.WaitAsync(Guard, Token);
        var duplicate = host.Router.RouteAsync(Event("one"), Token).AsTask();
        var conflict = host.Router.RouteAsync(Event("one", EventId.Create("changed")), Token).AsTask();
        resume.TrySetResult();
        (await first.WaitAsync(Guard, Token)).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        (await duplicate.WaitAsync(Guard, Token)).Status.Should().Be(EphemeralEventRouteStatus.Duplicate);
        (await conflict.WaitAsync(Guard, Token)).Status.Should().Be(EphemeralEventRouteStatus.EventConflict);
        calls.Should().Be(1);
        (await instance.GetSnapshotAsync(Token)).ActiveWaits.Should().ContainSingle();
        (await host.Router.RouteAsync(Event("two"), Token)).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        calls.Should().Be(2);
    }

    [Trait("AC", "AC-640")]
    [Theory]
    [InlineData("wait")]
    [InlineData("delay")]
    [InlineData("existing")]
    public async Task PrecommitTimerRollback_ReleasesOnlyDiscardedRegistrations(string kind)
    {
        var clock = new FakeTimeProvider(Now);
        using var gateClock = new HostGateClock(clock);
        var fault = new PrecommitFaultClock(gateClock);
        await using var host = new Host(fault);
        var retryDispatching = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        gateClock.BeforeChange = delay =>
        {
            if (delay == TimeSpan.FromMilliseconds(100)) retryDispatching.TrySetResult(host.Engine.IsTimerDispatching);
        };
        var firstThrow = Signal();
        var retried = Signal();
        var parkedAgain = Signal();
        var attempts = 0;
        var returned = 0;
        bool Select()
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                firstThrow.TrySetResult();
                fault.FailNextRead();
                return true;
            }
            retried.TrySetResult();
            return false;
        }
        var root = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role }).Then<RollbackEntryStep>();
        EphemeralWorkflowDefinition<string> definition;
        if (kind == "existing")
        {
            definition = root.Parallel<string>(branches => branches
                    .Branch<State>(AuthoredBranchId.Create("parked"), _ => new State(),
                        branch => branch.Wait(Ready, _ => Key, TimeSpan.FromMinutes(10)).Return(_ => "parked"))
                    .Branch<State>(AuthoredBranchId.Create("timer"), _ => new State(),
                        branch => branch.Delay(TimeSpan.FromSeconds(1)).If(_ => Select(), b => b.Delay(TimeSpan.FromSeconds(1))).Return(_ => "timer")))
                .WhenAll((parent, _) => parent.Value).End().Build();
        }
        else
        {
            definition = root.Delay(TimeSpan.FromSeconds(1)).Parallel<string>(branches => branches
                    .Branch<State>(AuthoredBranchId.Create("speculative"), _ => new State(), branch =>
                    {
                        var parked = kind == "wait"
                            ? branch.Wait(Ready, _ =>
                            {
                                if (Volatile.Read(ref attempts) > 0) parkedAgain.TrySetResult();
                                return Key;
                            }, TimeSpan.FromMinutes(10))
                            : branch.Delay(TimeSpan.FromSeconds(1));
                        parked.Return(_ => { Interlocked.Increment(ref returned); return "parked"; });
                    })
                    .Branch<State>(AuthoredBranchId.Create("selector"), _ => new State(),
                        branch => branch.If(_ => Select(), b => b.Delay(TimeSpan.FromSeconds(1))).Return(_ => "selector")))
                .WhenAll((parent, _) => parent.Value).End().Build();
        }
        var instance = await host.Start(definition, "victim");
        host.Storage.TryGet(instance.InstanceId, out var raw).Should().BeTrue();
        var actual = (WorkflowInstance<State>)raw!;
        var before = await host.Lane.RunAsync(instance.InstanceId,
            _ => Task.FromResult(actual.ToSnapshot().ActiveWaits.ToArray()), Token);
        clock.Advance(TimeSpan.FromSeconds(1));
        await firstThrow.Task.WaitAsync(Guard, Token);
        (await retryDispatching.Task.WaitAsync(Guard, Token)).Should().BeTrue(
            "the dispatcher must finish arming the retry before reporting idle");
        await Until(() => !host.Engine.IsTimerDispatching);
        var after = await host.Lane.RunAsync(instance.InstanceId,
            _ => Task.FromResult(actual.ToSnapshot().ActiveWaits.ToArray()), Token);
        if (kind == "wait")
        {
            after.Should().BeEmpty("the rolled-back graph owns no speculative wait");
            host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key).Should().BeNull();
            var competitor = await host.Start(definition, "competitor");
            (await competitor.GetSnapshotAsync(Token)).ActiveWaits.Should().ContainSingle();
            (await competitor.TerminateAsync(Token)).Should().Be(WorkflowTerminationStatus.Terminated);
            await competitor.WaitForSettlementAsync(Token);
        }
        else if (kind == "existing")
        {
            before.Should().ContainSingle();
            var retained = after.Should().ContainSingle().Which;
            retained.WaitId.Should().Be(before[0].WaitId);
            retained.Deadline.Should().Be(before[0].Deadline);
            retained.CorrelationId.Should().Be(before[0].CorrelationId);
        }
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await retried.Task.WaitAsync(Guard, Token);
        await Until(() => !host.Engine.IsTimerDispatching);
        if (kind == "delay")
        {
            clock.Advance(TimeSpan.FromMilliseconds(900)); // discarded delay's deadline
            await Until(() => !host.Engine.IsTimerDispatching);
            returned.Should().Be(0, "the replacement delay is due 100ms later");
            (await instance.GetSnapshotAsync(Token)).Status.Should().Be(WorkflowInstanceStatus.Waiting);
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Until(() => !host.Engine.IsTimerDispatching);
        }
        else
        {
            if (kind == "wait") await parkedAgain.Task.WaitAsync(Guard, Token);
            var fresh = await instance.GetSnapshotAsync(Token);
            fresh.ActiveWaits.Should().ContainSingle();
            (await host.Router.RouteAsync(WorkflowInboundEvent.Create(Ready, EventId.Create("finish"), Key,
                null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(instance.InstanceId)), Token))
                .Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        }
        await Until(async () => (await instance.GetSnapshotAsync(Token)).Status == WorkflowInstanceStatus.Completed);
        attempts.Should().Be(2);
        returned.Should().Be(kind == "existing" ? 0 : 1);
        (await instance.GetSnapshotAsync(Token)).ActiveWaits.Should().BeEmpty();
        host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key).Should().BeNull();
        await instance.WaitForSettlementAsync(Token);
    }

    [Trait("AC", "AC-641")]
    [Theory]
    [InlineData("step")]
    [InlineData("merge")]
    [InlineData("child")]
    public async Task TimerFaultAfterIrreversibleProgress_DoesNotReplayTheCommittedWork(string kind)
    {
        var clock = new FakeTimeProvider(Now);
        await using var host = new Host(clock);
        var firstFault = Signal();
        var attempts = 0;
        var calls = 0;
        var following = 0;
        var observed = new List<EventEnvelope?>();
        bool Fault()
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                firstFault.TrySetResult();
                throw new InvalidOperationException($"after-{kind}-commit");
            }
            return true;
        }
        var root = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role });
        EphemeralWorkflowDefinition<string> definition;
        if (kind == "step")
        {
            definition = root.Wait(TypedReady, _ => Key).Delay(TimeSpan.FromSeconds(1))
                .Then(context =>
                {
                    calls++;
                    observed.Add(context.ResumedEvent);
                    context.State.Count++;
                    return ValueTask.CompletedTask;
                }).If(_ => Fault(), _ => { })
                .Then(_ => { following++; return ValueTask.CompletedTask; }).End().Build();
        }
        else if (kind == "merge")
        {
            definition = root.Delay(TimeSpan.FromSeconds(1))
                .ForEach<int, State, string>(_ => [], ForEachOptions.Create(1, 1),
                    _ => new State(), body => body.Return(_ => "unused"))
                .WhenAll((parent, _) =>
                {
                    calls++;
                    return new State { Role = parent.Value.Role, Count = parent.Value.Count + 1 };
                }).If(_ => Fault(), _ => { })
                .Then(_ => { following++; return ValueTask.CompletedTask; }).End().Build();
        }
        else
        {
            definition = root.Delay(TimeSpan.FromSeconds(1)).Parallel<string>(branches => branches
                    .Branch<State>(AuthoredBranchId.Create("committed"), _ => new State(),
                        body => body.Return(_ => { calls++; return "selected-child"; }))
                    .Branch<State>(AuthoredBranchId.Create("fault"), _ => new State(),
                        body => body.If(_ => Fault(), _ => { }).Return(_ => "other-child")))
                .WhenAll((parent, _) => parent.Value)
                .Then(_ => { following++; return ValueTask.CompletedTask; }).End().Build();
        }
        var instance = await host.Start(definition, "progress");
        var eventId = EventId.Create("before-delay");
        var cause = EventId.Create("before-event");
        if (kind == "step")
            (await host.Router.RouteAsync(WorkflowInboundEvent<Payload>.Create(TypedReady, eventId,
                Key, cause, Now, new WorkflowEventRoute.Direct(instance.InstanceId), new Payload("retained", [])), Token))
                .Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await firstFault.Task.WaitAsync(Guard, Token);
        await Until(() => !host.Engine.IsTimerDispatching);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await Until(() => !host.Engine.IsTimerDispatching);
        calls.Should().Be(1, "completed work cannot be replayed by a timer retry");
        following.Should().Be(0);
        var snapshot = await instance.GetSnapshotAsync(Token);
        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        snapshot.Failure!.Message.Should().Contain($"after-{kind}-commit");
        snapshot.Failure.AuthoredLocation.Value.Should().Be(kind switch
        {
            "step" => "workflow:$/n:00000004",
            "merge" => "workflow:$/n:00000003",
            _ => "workflow:$/n:00000002/parallel:00000001/n:00000000"
        });
        if (kind == "child")
            snapshot.Failure.Occurrence.Should().BeOfType<FailureOccurrence.Branch>()
                .Which.BranchId.Should().Be(AuthoredBranchId.Create("fault"));
        else snapshot.Failure.Occurrence.Should().BeOfType<FailureOccurrence.Root>();
        (await instance.GetStateAsync<State>(Token)).Count.Should().Be(kind == "child" ? 0 : 1);
        if (kind == "step")
        {
            var envelope = Assert.IsType<EventEnvelope>(Assert.Single(observed));
            envelope.EventId.Should().Be(eventId);
            envelope.CausationEventId.Should().Be(cause);
            envelope.EventContract.Should().Be(TypedReady);
            envelope.CorrelationId.Should().Be(Key);
            envelope.OccurredAt.Should().Be(Now.ToUniversalTime());
            envelope.GetPayload(TypedReady).Text.Should().Be("retained");
        }
        await instance.WaitForSettlementAsync(Token);
    }

    [Trait("AC", "AC-641")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterTimerProgress_DoesNotRestoreTheDischargedTimerBeforeTerminalCommit(bool hostGate)
    {
        var clock = new FakeTimeProvider(Now);
        using var gateClock = new HostGateClock(clock);
        var selectorEntered = Signal();
        using var releaseSelector = new ManualResetEventSlim();
        var observerQueued = Signal();
        var observerEntered = Signal();
        var releaseObserver = Signal();
        var armObserver = false;
        var lane = new InstanceExecutionLane(onWorkItemEnqueued: _ =>
        {
            if (Volatile.Read(ref armObserver)) observerQueued.TrySetResult();
        });
        await using var host = new Host(gateClock, lane);
        var calls = 0;
        var following = 0;
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role }).Delay(TimeSpan.FromSeconds(1))
            .Then(context => { calls++; context.State.Count++; return ValueTask.CompletedTask; })
            .If(_ =>
            {
                selectorEntered.TrySetResult();
                if (!releaseSelector.Wait(Guard, Token)) throw new TimeoutException("selector was not released");
                return true;
            }, _ => { })
            .Then(_ => { following++; return ValueTask.CompletedTask; }).End().Build();
        var instance = await host.Start(definition, "cancelled-progress");
        host.Storage.TryGet(instance.InstanceId, out var raw).Should().BeTrue();
        var actual = (WorkflowInstance<State>)raw!;
        using var instanceToken = actual.CreateLinkedExecutionToken(CancellationToken.None);
        Task? observer = null;
        Task<WorkflowCancellationRequestStatus>? command = null;
        Task<EphemeralHostShutdownResult>? stop = null;
        var unresolved = true;
        using var releaseDispatch = new ManualResetEventSlim();
        var dispatchEntered = Signal();
        CancellationTokenSource? heldLink = null;
        CancellationTokenRegistration heldRegistration = default;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await selectorEntered.Task.WaitAsync(Guard, Token);
            Volatile.Write(ref armObserver, true);
            observer = lane.RunAsync(instance.InstanceId, async _ =>
            {
                unresolved = actual.HasUnresolvedRuntimeWork;
                observerEntered.TrySetResult();
                await releaseObserver.Task;
            }, Token);
            await observerQueued.Task.WaitAsync(Guard, Token);
            Volatile.Write(ref armObserver, false);
            if (hostGate)
            {
                gateClock.Arm = true;
                stop = host.Engine.HostLifetime.StopAsync(Timeout.InfiniteTimeSpan, Token).AsTask();
                await gateClock.DisposeEntered.Task.WaitAsync(Guard, Token);
                host.Engine.HostLifetime.IsStopping.Should().BeTrue();
                instanceToken.IsCancellationRequested.Should().BeFalse(
                    "timer disposal holds the stop worker before it can signal this instance");
            }
            else
            {
                heldLink = actual.CreateLinkedExecutionToken(CancellationToken.None);
                heldRegistration = heldLink.Token.Register(() =>
                {
                    dispatchEntered.TrySetResult();
                    if (!releaseDispatch.Wait(Guard, Token)) throw new TimeoutException("cancellation propagation was not released");
                });
                command = instance.RequestCancellationAsync(Token).AsTask();
                await dispatchEntered.Task.WaitAsync(Guard, Token);
                actual.IsCancellationRequested.Should().BeTrue();
                instanceToken.IsCancellationRequested.Should().BeFalse("the new callback holds notification to earlier execution links");
            }
            releaseSelector.Set();
            await observerEntered.Task.WaitAsync(Guard, Token);
            unresolved.Should().BeFalse("the committed timer cannot be restored before the queued cancellation runs");
            calls.Should().Be(1);
            following.Should().Be(0);
            releaseObserver.TrySetResult();
            gateClock.ReleaseDispose.Set();
            if (hostGate)
            {
                (await stop!.WaitAsync(Guard, Token)).Should().BeOfType<EphemeralHostShutdownResult.Completed>();
                actual.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
                actual.State.Count.Should().Be(1);
            }
            else
            {
                (await command!.WaitAsync(Guard, Token)).Should().Be(WorkflowCancellationRequestStatus.Requested);
                (await instance.GetSnapshotAsync(Token)).Status.Should().Be(WorkflowInstanceStatus.Cancelled);
                (await instance.GetStateAsync<State>(Token)).Count.Should().Be(1);
            }
            var settlement = instance.WaitForSettlementAsync(Token).AsTask();
            if (!hostGate) settlement.IsCompleted.Should().BeFalse("the original cancellation callback is still owned");
            releaseDispatch.Set();
            await settlement.WaitAsync(Guard, Token);
        }
        finally
        {
            releaseSelector.Set();
            releaseObserver.TrySetResult();
            gateClock.ReleaseDispose.Set();
            releaseDispatch.Set();
            heldRegistration.Dispose();
            heldLink?.Dispose();
#pragma warning disable xUnit1051 // Drain admitted lane work even when its test observer is cancelled.
            try { if (observer is not null) await observer.WaitAsync(Guard); }
            finally
            {
                try { if (command is not null) await command.WaitAsync(Guard); }
                finally { if (stop is not null) await stop.WaitAsync(Guard); }
            }
#pragma warning restore xUnit1051
        }
        if (!hostGate)
        {
            await AssertCancellationDuringFinalSelector(throwSelector: false);
            await AssertCancellationDuringFinalSelector(throwSelector: true);
            await AssertEarlierTerminalPreservesAcceptedRequest();
        }
    }

    [Trait("AC", "AC-641")]
    [Theory]
    [InlineData(WorkflowInstanceStatus.Completed)]
    [InlineData(WorkflowInstanceStatus.Failed)]
    [InlineData(WorkflowInstanceStatus.Cancelled)]
    public async Task TerminalOutputCannotPrecedeItsCommittedState(WorkflowInstanceStatus status)
    {
        var clock = new FakeTimeProvider(Now);
        using var publication = new PublicationGate();
        await using var host = new Host(clock, storage: publication);
        var selecting = Signal();
        using var resume = new ManualResetEventSlim();
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role }).Delay(TimeSpan.FromSeconds(1))
            .Then(context => { context.State.Count++; return ValueTask.CompletedTask; })
            .End(state =>
            {
                selecting.TrySetResult();
                if (!resume.Wait(Guard, Token)) throw new TimeoutException("selector was not released");
                if (status == WorkflowInstanceStatus.Failed) throw new InvalidOperationException("selector failed");
                return state.Value.Count;
            }).Build();
        var job = (await host.Registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(
            "terminal", StartIdempotencyKey.Create("terminal"), Token)).GetHandleOrThrow();
        (await job.GetStateAsync<State>(Token)).Count.Should().Be(0);
        Task<WorkflowCancellationRequestStatus>? request = null;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await selecting.Task.WaitAsync(Guard, Token);
            if (status == WorkflowInstanceStatus.Cancelled)
                request = job.RequestCancellationAsync(Token).AsTask();
            resume.Set();
            await publication.Entered.Task.WaitAsync(Guard, Token);
            (await job.GetOutputAsync(Token)).Should().BeOfType<WorkflowOutputResult<int>.Pending>();
            (await job.GetSnapshotAsync(Token)).Status.Should().NotBe(status);
            (await job.GetStateAsync<State>(Token)).Count.Should().Be(0);
            var waiting = job.WaitForOutputAsync(Token).AsTask();
            waiting.IsCompleted.Should().BeFalse();
            publication.Resume.Set();
            if (status == WorkflowInstanceStatus.Completed)
                (await waiting.WaitAsync(Guard, Token)).Should().Be(1);
            else
                await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => waiting.WaitAsync(Guard, Token));
            (await job.GetSnapshotAsync(Token)).Status.Should().Be(status);
            (await job.GetStateAsync<State>(Token)).Count.Should().Be(1);
            if (request is not null)
                (await request.WaitAsync(Guard, Token)).Should().Be(WorkflowCancellationRequestStatus.Requested);
            await job.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        }
        finally
        {
            resume.Set();
            publication.Resume.Set();
        }
    }

    private static async Task AssertCancellationDuringFinalSelector(bool throwSelector)
    {
        var clock = new FakeTimeProvider(Now);
        await using var host = new Host(clock);
        var entered = Signal();
        var dispatchEntered = Signal();
        using var releaseSelector = new ManualResetEventSlim();
        using var releaseDispatch = new ManualResetEventSlim();
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role }).Delay(TimeSpan.FromSeconds(1))
            .Then(context => { context.State.Count++; return ValueTask.CompletedTask; })
            .End(state =>
            {
                entered.TrySetResult();
                if (!releaseSelector.Wait(Guard, Token)) throw new TimeoutException("final selector was not released");
                if (throwSelector) throw new InvalidOperationException("business failure after accepted cancellation");
                return state.Value.Count;
            }).Build();
        var instance = (await host.Registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(
            "final-cancellation", StartIdempotencyKey.Create(Guid.NewGuid().ToString()), Token)).GetHandleOrThrow();
        host.Storage.TryGet(instance.InstanceId, out var raw).Should().BeTrue();
        var actual = (WorkflowInstance<State>)raw!;
        using var earlierLink = actual.CreateLinkedExecutionToken(CancellationToken.None);
        CancellationTokenSource? heldLink = null;
        CancellationTokenRegistration registration = default;
        Task<WorkflowCancellationRequestStatus>? request = null;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await entered.Task.WaitAsync(Guard, Token);
            heldLink = actual.CreateLinkedExecutionToken(CancellationToken.None);
            registration = heldLink.Token.Register(() =>
            {
                dispatchEntered.TrySetResult();
                if (!releaseDispatch.Wait(Guard, Token)) throw new TimeoutException("final cancellation propagation was not released");
            });
            request = instance.RequestCancellationAsync(Token).AsTask();
            await dispatchEntered.Task.WaitAsync(Guard, Token);
            actual.IsCancellationRequested.Should().BeTrue();
            earlierLink.IsCancellationRequested.Should().BeFalse();
            (await instance.RequestCancellationAsync(Token)).Should().Be(WorkflowCancellationRequestStatus.AlreadyRequested);
            releaseSelector.Set();
            (await request.WaitAsync(Guard, Token)).Should().Be(WorkflowCancellationRequestStatus.Requested);
            // Requested acknowledges the stop while the detached selector may still be
            // returning. Publication must not wait for the blocked cancellation handler.
            await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() =>
                instance.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
            earlierLink.IsCancellationRequested.Should().BeFalse("the held callback must not have escaped through its guard timeout");
            var snapshot = await instance.GetSnapshotAsync(Token);
            snapshot.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
            (await instance.GetStateAsync<State>(Token)).Count.Should().Be(1);
            var terminal = actual.ToSnapshot().LifecycleEvents.Where(item => item.EventName is
                "InstanceCancelled" or "InstanceCompleted" or "InstanceFailed").ToArray();
            terminal.Should().ContainSingle().Which.EventName.Should().Be("InstanceCancelled");
            releaseDispatch.Set();
            await instance.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
            (await instance.RequestCancellationAsync(Token)).Should().Be(WorkflowCancellationRequestStatus.AlreadyTerminal);
        }
        finally
        {
            releaseSelector.Set(); releaseDispatch.Set();
            registration.Dispose(); heldLink?.Dispose();
            if (request is not null) await Record.ExceptionAsync(async () => await request.WaitAsync(Guard, Token));
        }
        // Reverse order: ordinary completion wins before the request and retains its output and event.
        var completedDefinition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role, Count = 42 }).End(state => state.Value.Count).Build();
        var completed = (await host.Registry.Register(completedDefinition).GetHandleOrThrow().StartOrGetAsync(
            "completed-first", StartIdempotencyKey.Create(Guid.NewGuid().ToString()), Token)).GetHandleOrThrow();
        (await completed.WaitForOutputAsync(Token)).Should().Be(42);
        (await completed.RequestCancellationAsync(Token)).Should().Be(WorkflowCancellationRequestStatus.AlreadyTerminal);
        (await completed.GetSnapshotAsync(Token)).Status.Should().Be(WorkflowInstanceStatus.Completed);
        (await completed.WaitForOutputAsync(Token)).Should().Be(42);
    }

    private static async Task AssertEarlierTerminalPreservesAcceptedRequest()
    {
        await using var host = new Host(new FakeTimeProvider(Now));
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role }).Wait(Ready, _ => Key).End().Build();
        var instance = await host.Start(definition, "termination-first-in-lane");
        host.Storage.TryGet(instance.InstanceId, out var raw).Should().BeTrue();
        var actual = (WorkflowInstance<State>)raw!;
        var entered = Signal(); var release = Signal();
        var observer = host.Lane.RunAsync(instance.InstanceId, async _ =>
        {
            entered.TrySetResult(); await release.Task;
        }, Token);
        Task<WorkflowTerminationStatus>? termination = null;
        Task<WorkflowCancellationRequestStatus>? request = null;
        try
        {
            await entered.Task.WaitAsync(Guard, Token);
            termination = instance.TerminateAsync(Token).AsTask();
            request = instance.RequestCancellationAsync(Token).AsTask();
            actual.IsCancellationRequested.Should().BeTrue();
            (await instance.RequestCancellationAsync(Token)).Should().Be(WorkflowCancellationRequestStatus.AlreadyRequested);
            release.TrySetResult();
            (await termination.WaitAsync(Guard, Token)).Should().Be(WorkflowTerminationStatus.Terminated);
            (await request.WaitAsync(Guard, Token)).Should().Be(WorkflowCancellationRequestStatus.Requested);
            var snapshot = await instance.GetSnapshotAsync(Token);
            snapshot.Status.Should().Be(WorkflowInstanceStatus.Terminated);
            actual.ToSnapshot().LifecycleEvents.Where(item => item.EventName is "InstanceTerminated" or "InstanceCancelled")
                .Should().ContainSingle().Which.EventName.Should().Be("InstanceTerminated");
            (await instance.RequestCancellationAsync(Token)).Should().Be(WorkflowCancellationRequestStatus.AlreadyTerminal);
            await instance.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        }
        finally
        {
            release.TrySetResult();
            await Record.ExceptionAsync(async () => await observer.WaitAsync(Guard, Token));
            if (termination is not null) await Record.ExceptionAsync(async () => await termination.WaitAsync(Guard, Token));
            if (request is not null) await Record.ExceptionAsync(async () => await request.WaitAsync(Guard, Token));
        }
    }

    [Fact]
    [Trait("AC", "AC-641")]
    public async Task CommittedTimeout_ReleasesRouteBeforeContinuationAndCannotEraseSuccessor()
    {
        var clock = new FakeTimeProvider(Now);
        var gate = new BodyGate();
        await using var host = new Host(clock, gate: gate);
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role }).Parallel<string>(branches => branches
                .Branch<State>(AuthoredBranchId.Create("timed"), _ => new State(),
                    body => body.Wait(Ready, _ => Key, TimeSpan.FromSeconds(1)).Return(_ => "unreachable"))
                .Branch<State>(AuthoredBranchId.Create("success"), _ => new State(),
                    body => body.Return(_ => "success")))
            .WhenAllOutcomes((parent, _) => parent.Value).Then<GateStep>().End().Build();
        var first = await host.Start(definition, "first");
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await gate.Entered.Task.WaitAsync(Guard, Token);
            var successor = await host.Start(definition, "second").WaitAsync(Guard, Token);
            host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key).Should().Be(successor.InstanceId);
            (await first.TerminateAsync(Token).AsTask().WaitAsync(Guard, Token)).Should().Be(WorkflowTerminationStatus.Terminated);
            gate.Release.TrySetResult();
            await first.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
            host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key).Should().Be(successor.InstanceId);
            await successor.TerminateAsync(Token);
        }
        finally { gate.Release.TrySetResult(); }
    }

    [Trait("AC", "AC-641")]
    [Theory]
    [InlineData("fault")]
    [InlineData("cancel")]
    [InlineData("terminate")]
    public async Task CommittedTimeout_LaterFaultOrCancellationCannotRestoreItsEventArm(string mode)
    {
        var clock = new FakeTimeProvider(Now);
        var gate = new BodyGate();
        var observerQueued = Signal();
        var observerEntered = Signal();
        var releaseObserver = Signal();
        var faultEntered = Signal();
        var armObserver = false;
        var lane = new InstanceExecutionLane(onWorkItemEnqueued: _ =>
        {
            if (Volatile.Read(ref armObserver)) observerQueued.TrySetResult();
        });
        await using var host = new Host(clock, lane, gate);
        var merges = 0;
        var following = 0;
        var joined = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role }).Parallel<string>(branches => branches
                .Branch<State>(AuthoredBranchId.Create("timed"), _ => new State(),
                    body => body.Wait(Ready, _ => Key, TimeSpan.FromSeconds(1)).Return(_ => "unreachable"))
                .Branch<State>(AuthoredBranchId.Create("success"), _ => new State(),
                    body => body.Return(_ => "success")))
            .WhenAllOutcomes((parent, outcomes) =>
            {
                merges++;
                outcomes[0].Should().BeOfType<BranchOutcome<string>.Failed>();
                outcomes[1].Should().BeOfType<BranchOutcome<string>.Succeeded>();
                return new State { Role = parent.Value.Role, Count = 1 };
            });
        var definition = (mode == "fault"
            ? joined.If(_ => { faultEntered.TrySetResult(); throw new InvalidOperationException("post-timeout-structural"); }, _ => { })
            : joined.Then<GateStep>())
            .Then(_ => { following++; return ValueTask.CompletedTask; }).End().Build();
        var instance = await host.Start(definition, "timeout");
        host.Storage.TryGet(instance.InstanceId, out var raw).Should().BeTrue();
        var actual = (WorkflowInstance<State>)raw!;
        Task? observer = null;
        Task? command = null;
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            if (mode == "fault")
            {
                await faultEntered.Task.WaitAsync(Guard, Token);
                await Until(() => !host.Engine.IsTimerDispatching);
                var oldWaits = await lane.RunAsync(instance.InstanceId,
                    _ => Task.FromResult(actual.ToSnapshot().ActiveWaits.Count), Token);
                oldWaits.Should().Be(0, "a committed timeout cannot restore the old event arm");
                host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key).Should().BeNull();
            }
            else
            {
                await gate.Entered.Task.WaitAsync(Guard, Token);
                var oldWaits = -1;
                InstanceId? oldOwner = null;
                Volatile.Write(ref armObserver, true);
                observer = lane.RunAsync(instance.InstanceId, async _ =>
                {
                    oldWaits = actual.ToSnapshot().ActiveWaits.Count;
                    oldOwner = host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key);
                    observerEntered.TrySetResult();
                    await releaseObserver.Task;
                }, Token);
                await observerQueued.Task.WaitAsync(Guard, Token);
                Volatile.Write(ref armObserver, false);
                // Inspect the discharged obligation while the body remains blocked.
                // A priority control can now publish before an ordinary queued observer.
                var discharged = await lane.RunControlAsync(instance.InstanceId, active =>
                    (active, count: actual.ToSnapshot().ActiveWaits.Count)).WaitAsync(Guard, Token);
                discharged.active.Should().BeTrue();
                discharged.count.Should().Be(0);
                host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key).Should().BeNull();
                command = mode == "terminate" ? instance.TerminateAsync(Token).AsTask() : instance.RequestCancellationAsync(Token).AsTask();
                await gate.Cancelled.Task.WaitAsync(Guard, Token);
                gate.ExecutionToken.IsCancellationRequested.Should().BeTrue();
                await command.WaitAsync(Guard, Token);
                (await instance.GetSnapshotAsync(Token)).Status.Should().Be(mode == "terminate"
                    ? WorkflowInstanceStatus.Terminated : WorkflowInstanceStatus.CancellationRequested);
                gate.Release.TrySetResult();
                await observerEntered.Task.WaitAsync(Guard, Token);
                oldWaits.Should().Be(0, "terminal cleanup cannot conceal a restored timeout arm");
                oldOwner.Should().BeNull();
                releaseObserver.TrySetResult();
                await command.WaitAsync(Guard, Token);
            }
            var snapshot = await instance.GetSnapshotAsync(Token);
            snapshot.Status.Should().Be(mode == "fault" ? WorkflowInstanceStatus.Failed
                : mode == "terminate" ? WorkflowInstanceStatus.Terminated : WorkflowInstanceStatus.Cancelled);
            snapshot.ActiveWaits.Should().BeEmpty();
            merges.Should().Be(1);
            following.Should().Be(0);
            (await instance.GetStateAsync<State>(Token)).Count.Should().Be(1);
            if (mode == "fault")
            {
                snapshot.Failure!.Message.Should().Contain("post-timeout-structural");
                snapshot.Failure.AuthoredLocation.Value.Should().Be("workflow:$/n:00000002");
                snapshot.Failure.Occurrence.Should().BeOfType<FailureOccurrence.Root>();
            }
            else snapshot.Failure.Should().BeNull();
            (await host.Router.RouteAsync(WorkflowInboundEvent.Create(Ready, EventId.Create("too-late"), Key,
                null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(instance.InstanceId)), Token))
                .Status.Should().Be(EphemeralEventRouteStatus.InstanceTerminal);
            await instance.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        }
        finally
        {
            gate.Release.TrySetResult();
            releaseObserver.TrySetResult();
#pragma warning disable xUnit1051 // Drain admitted work independently of local test cancellation.
            try { if (observer is not null) await observer.WaitAsync(Guard); }
            finally { if (command is not null) await command.WaitAsync(Guard); }
#pragma warning restore xUnit1051
        }
    }

    [Trait("AC", "AC-642")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualTimerObserverCancellation_PreservesAdmittedWorkAndRemainingBatchClaims(bool afterEntry)
    {
        var clock = new PassiveClock();
        var gate = new BodyGate { HoldRole = "first" };
        var earlierEntered = Signal();
        var releaseEarlier = Signal();
        var dispatchQueued = Signal();
        var armQueue = false;
        var lane = new InstanceExecutionLane(onWorkItemEnqueued: _ =>
        {
            if (Volatile.Read(ref armQueue)) dispatchQueued.TrySetResult();
        });
        await using var host = new Host(clock, lane, gate);
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role }).Delay(TimeSpan.FromSeconds(1))
            .Then<GateStep>().Wait(Ready, state => CorrelationId.Create(state.Value.Role)).End().Build();
        var first = await host.Start(definition, "first");
        var second = await host.Start(definition, "second");
        clock.LiveServiceTimers.Should().Be(2);
        clock.Advance(TimeSpan.FromSeconds(1));
        using var observer = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task? earlier = null;
        Task<Exception?>? outcome = null;
        try
        {
            if (!afterEntry)
            {
                earlier = lane.RunAsync(first.InstanceId, async _ =>
                {
                    earlierEntered.TrySetResult();
                    await releaseEarlier.Task;
                }, Token);
                await earlierEntered.Task.WaitAsync(Guard, Token);
                Volatile.Write(ref armQueue, true);
            }
            var dispatch = host.Engine.FireDueTimersAsync(observer.Token);
            outcome = Record.ExceptionAsync(async () => await dispatch).AsTask();
            if (afterEntry)
            {
                await gate.Entered.Task.WaitAsync(Guard, Token);
                observer.Cancel();
                gate.ExecutionToken.IsCancellationRequested.Should().BeFalse(
                    "local dispatcher cancellation cannot cancel an admitted instance callback");
            }
            else
            {
                await dispatchQueued.Task.WaitAsync(Guard, Token);
                observer.Cancel();
                gate.Calls.Should().BeEmpty();
            }
        }
        finally
        {
            Volatile.Write(ref armQueue, false);
            releaseEarlier.TrySetResult();
            gate.Release.TrySetResult();
#pragma warning disable xUnit1051 // Real admitted operations must be observed even when the test observer cancels.
            try { if (earlier is not null) await earlier.WaitAsync(Guard); }
            finally { if (outcome is not null) await outcome.WaitAsync(Guard); }
#pragma warning restore xUnit1051
        }
        (await outcome!.WaitAsync(Guard, Token)).Should().BeAssignableTo<OperationCanceledException>();
        clock.LiveServiceTimers.Should().Be(afterEntry ? 1 : 2,
            "completed callbacks must dispose their service timer before local observation cancellation");
        var remaining = await host.Engine.FireDueTimersAsync(Token).WaitAsync(Guard, Token);
        if (afterEntry)
            remaining.Should().ContainSingle().Which.InstanceId.Should().Be(second.InstanceId);
        else remaining.Select(snapshot => snapshot.InstanceId).Should().BeEquivalentTo([first.InstanceId, second.InstanceId]);
        gate.Calls.Count(role => role == "first").Should().Be(1);
        gate.Calls.Count(role => role == "second").Should().Be(1);
        clock.LiveServiceTimers.Should().Be(0,
            "claimed records cannot hide a leaked clock timer while both workflows remain waiting");
        (await host.Engine.FireDueTimersAsync(Token).WaitAsync(Guard, Token)).Should().BeEmpty(
            "successful timers must already be discharged, including a callback whose observer cancelled");
        foreach (var (instance, role) in new[] { (first, "first"), (second, "second") })
        {
            (await instance.GetSnapshotAsync(Token)).Status.Should().Be(WorkflowInstanceStatus.Waiting);
            (await host.Router.RouteAsync(WorkflowInboundEvent.Create(Ready, EventId.Create($"finish-{role}"),
                CorrelationId.Create(role), null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(instance.InstanceId)), Token))
                .Status.Should().Be(EphemeralEventRouteStatus.Accepted);
            (await instance.GetSnapshotAsync(Token)).Status.Should().Be(WorkflowInstanceStatus.Completed);
            await instance.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        }
    }

    [Trait("AC", "AC-641")]
    [Fact]
    public async Task ForEachTimeout_RecordsItsIndexedOutcomeAndAdmitsThePendingItem()
    {
        var clock = new FakeTimeProvider(Now);
        await using var host = new Host(clock);
        var pendingKey = CorrelationId.Create("pending-item");
        WorkflowFailure? timedFailure = null;
        var merges = 0;
        var following = 0;
        var definition = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role })
            .ForEach<int, State, int>(_ => [0, 1], ForEachOptions.Create(2, 1),
                item => new State { Index = item.Index }, body => body
                    .If(state => state.Value.Index == 0,
                        timed => timed.Wait(Ready, _ => Key, TimeSpan.FromSeconds(1)),
                        pending => pending.Wait(Ready, _ => pendingKey))
                    .Return(state => state.Value.Index))
            .WhenAllOutcomes((parent, values) =>
            {
                merges++;
                values.Select(value => value.Index).Should().Equal(0, 1);
                timedFailure = values[0].Should().BeOfType<ForEachItemOutcome<int>.Failed>().Which.Failure;
                values[1].Should().BeOfType<ForEachItemOutcome<int>.Succeeded>().Which.Result.Should().Be(1);
                return new State { Role = parent.Value.Role, Count = 1 };
            }).Then(_ => { following++; return ValueTask.CompletedTask; }).End().Build();
        var instance = await host.Start(definition, "indexed-timeout");
        var first = (await instance.GetSnapshotAsync(Token)).ActiveWaits.Should().ContainSingle().Which;
        first.CorrelationId.Should().Be(Key);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Until(() => !host.Engine.IsTimerDispatching);
        var admitted = await instance.GetSnapshotAsync(Token);
        admitted.Status.Should().Be(WorkflowInstanceStatus.Waiting, "item1 must be admitted after item0's timeout outcome");
        var second = admitted.ActiveWaits.Should().ContainSingle().Which;
        second.CorrelationId.Should().Be(pendingKey);
        second.WaitId.Should().NotBe(first.WaitId);
        host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key).Should().BeNull();
        host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, pendingKey).Should().Be(instance.InstanceId);
        merges.Should().Be(0);
        following.Should().Be(0);
        (await host.Router.RouteAsync(WorkflowInboundEvent.Create(Ready, EventId.Create("pending-complete"), pendingKey,
            null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(instance.InstanceId)), Token))
            .Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        (await instance.GetSnapshotAsync(Token)).Status.Should().Be(WorkflowInstanceStatus.Completed);
        merges.Should().Be(1);
        following.Should().Be(1);
        timedFailure.Should().NotBeNull();
        timedFailure!.Code.Should().Be("WF-WAIT-TIMEOUT");
        timedFailure.AuthoredLocation.Value.Should().Be("workflow:$/n:00000001/foreach:body/n:00000000/if:true/n:00000000");
        timedFailure.Occurrence.Should().BeOfType<FailureOccurrence.Item>().Which.Index.Should().Be(0);
        (await instance.GetStateAsync<State>(Token)).Count.Should().Be(1);
        host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, pendingKey).Should().BeNull();
        await instance.WaitForSettlementAsync(Token);
    }

    [Trait("AC", "AC-641")]
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WaitTimeoutAndStepFailure_JoinInAuthoredOrderAfterBothResolve(bool items, bool timeoutFirst)
    {
        var clock = new FakeTimeProvider(Now);
        await using var host = new Host(clock);
        var stepKey = CorrelationId.Create("release-failed-step");
        var merges = 0;
        var following = 0;
        var root = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State { Role = role });
        EphemeralWorkflowDefinition<string> definition;
        if (items)
        {
            definition = root.ForEach<int, State, string>(_ => [0, 1], ForEachOptions.Create(2, 2),
                    item => new State { Index = item.Index }, body => body
                        .If(state => state.Value.Index == 0,
                            timed => timed.Wait(Ready, _ => Key, TimeSpan.FromSeconds(1)),
                            failed => failed.Wait(Ready, _ => stepKey).Then<FailSiblingStep>())
                        .Return(_ => "unreachable"))
                .WhenAll((parent, _) => { merges++; return parent.Value; })
                .Then(_ => { following++; return ValueTask.CompletedTask; }).End().Build();
        }
        else
        {
            definition = root.Parallel<string>(branches => branches
                    .Branch<State>(AuthoredBranchId.Create("timed"), _ => new State(),
                        body => body.Wait(Ready, _ => Key, TimeSpan.FromSeconds(1)).Return(_ => "unreachable"))
                    .Branch<State>(AuthoredBranchId.Create("step"), _ => new State(),
                        body => body.Wait(Ready, _ => stepKey).Then<FailSiblingStep>().Return(_ => "unreachable")))
                .WhenAll((parent, _) => { merges++; return parent.Value; })
                .Then(_ => { following++; return ValueTask.CompletedTask; }).End().Build();
        }
        var instance = await host.Start(definition, "aggregate");
        (await instance.GetSnapshotAsync(Token)).ActiveWaits.Should().HaveCount(2);
        async Task Timeout()
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Until(() => !host.Engine.IsTimerDispatching);
        }
        async Task FailStep()
        {
            var routeError = await Record.ExceptionAsync(async () =>
                await host.Router.RouteAsync(WorkflowInboundEvent.Create(Ready, EventId.Create("fail-step"), stepKey,
                    null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(instance.InstanceId)), Token));
            routeError.Should().BeNull("ordinary child failure must remain a committed outcome");
        }
        if (timeoutFirst) await Timeout(); else await FailStep();
        var between = await instance.GetSnapshotAsync(Token);
        between.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        between.ActiveWaits.Should().ContainSingle().Which.CorrelationId.Should().Be(timeoutFirst ? stepKey : Key);
        merges.Should().Be(0);
        following.Should().Be(0);
        if (timeoutFirst) await FailStep(); else await Timeout();
        var final = await instance.GetSnapshotAsync(Token);
        final.Status.Should().Be(WorkflowInstanceStatus.Failed);
        final.ActiveWaits.Should().BeEmpty();
        final.Failure!.Code.Should().Be("SFE-JOIN-FAILED");
        final.Failure.Causes.Should().HaveCount(2);
        var causes = final.Failure.Causes;
        causes.Select(cause => cause.Code).Should().Equal("WF-WAIT-TIMEOUT", "E06-STEP-FAILED");
        causes[0].Message.Should().Contain("timed out");
        causes[1].Message.Should().Be("ordinary-step-1");
        causes[0].AuthoredLocation.Value.Should().Be(items
            ? "workflow:$/n:00000001/foreach:body/n:00000000/if:true/n:00000000"
            : "workflow:$/n:00000001/parallel:00000000/n:00000000");
        causes[1].AuthoredLocation.Value.Should().Be(items
            ? "workflow:$/n:00000001/foreach:body/n:00000000/if:false/n:00000001"
            : "workflow:$/n:00000001/parallel:00000001/n:00000001");
        if (items)
        {
            causes[0].Occurrence.Should().BeOfType<FailureOccurrence.Item>().Which.Index.Should().Be(0);
            causes[1].Occurrence.Should().BeOfType<FailureOccurrence.Item>().Which.Index.Should().Be(1);
        }
        else
        {
            causes[0].Occurrence.Should().BeOfType<FailureOccurrence.Branch>().Which.BranchId.Should().Be(AuthoredBranchId.Create("timed"));
            causes[1].Occurrence.Should().BeOfType<FailureOccurrence.Branch>().Which.BranchId.Should().Be(AuthoredBranchId.Create("step"));
        }
        merges.Should().Be(0);
        following.Should().Be(0);
        host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, Key).Should().BeNull();
        host.Engine.FindCorrelationTarget(definition.DefinitionId, Ready, stepKey).Should().BeNull();
        await instance.WaitForSettlementAsync(Token);
    }

    private sealed class ExpectedStepFailure() : OrcaCoreException("E06-STEP-FAILED", "ordinary-step-1");
    private sealed class FailSiblingStep : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(new StepResult.Failed(new ExpectedStepFailure()));
    }

    private sealed class HostGateClock(FakeTimeProvider inner) : TimeProvider, IDisposable
    {
        private WrappedTimer? originalDelay;
        internal Action<TimeSpan>? BeforeChange;
        internal bool Arm;
        internal TaskCompletionSource DisposeEntered { get; } = Signal();
        internal ManualResetEventSlim ReleaseDispose { get; } = new();
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            if (state is not OrcaCore.Engine.Ephemeral.Timers.EphemeralTimerService) return timer;
            var wrapped = new WrappedTimer(this, timer);
            originalDelay ??= wrapped;
            return wrapped;
        }
        public void Dispose() { ReleaseDispose.Set(); ReleaseDispose.Dispose(); }
        private sealed class WrappedTimer(HostGateClock owner, ITimer innerTimer) : ITimer
        {
            private int held;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                owner.BeforeChange?.Invoke(dueTime);
                return innerTimer.Change(dueTime, period);
            }
            public void Dispose()
            {
                if (owner.Arm && ReferenceEquals(this, owner.originalDelay) && Interlocked.Exchange(ref held, 1) == 0)
                {
                    owner.DisposeEntered.TrySetResult();
#pragma warning disable xUnit1051 // Dependency disposal must finish even if the test observer was cancelled.
                    if (!owner.ReleaseDispose.Wait(Guard)) throw new TimeoutException("stop worker disposal gate was not released");
#pragma warning restore xUnit1051
                }
                innerTimer.Dispose();
            }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class PassiveClock : TimeProvider
    {
        private DateTimeOffset now = Now.ToUniversalTime();
        private int liveServiceTimers;
        internal int LiveServiceTimers => Volatile.Read(ref liveServiceTimers);
        public override DateTimeOffset GetUtcNow() => now;
        public override long GetTimestamp() => now.UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan amount) => now += amount;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (state is not global::OrcaCore.Engine.Ephemeral.Timers.EphemeralTimerService) return new PassiveTimer(null);
            Interlocked.Increment(ref liveServiceTimers);
            return new PassiveTimer(() => Interlocked.Decrement(ref liveServiceTimers));
        }
        private sealed class PassiveTimer(Action? onDispose) : ITimer
        {
            private int disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) onDispose?.Invoke(); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class BodyGate
    {
        internal TaskCompletionSource Entered { get; } = Signal();
        internal TaskCompletionSource Cancelled { get; } = Signal();
        internal TaskCompletionSource Release { get; } = Signal();
        internal CancellationToken ExecutionToken;
        internal string? HoldRole { get; set; }
        internal ConcurrentQueue<string> Calls { get; } = new();
    }

    private sealed class GateStep(BodyGate gate) : IStep<State>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            gate.Calls.Enqueue(context.State.Role);
            if (gate.HoldRole is null || gate.HoldRole == context.State.Role)
            {
                gate.ExecutionToken = cancellationToken;
                using var registration = cancellationToken.Register(() => gate.Cancelled.TrySetResult());
                gate.Entered.TrySetResult();
                await gate.Release.Task;
            }
            return new StepResult.Completed();
        }
    }

    private static Task Until(Func<bool> predicate) => Until(() => Task.FromResult(predicate()));
    private static async Task Until(Func<Task<bool>> predicate)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Token);
        guard.CancelAfter(Guard);
        while (!await predicate()) { guard.Token.ThrowIfCancellationRequested(); await Task.Yield(); }
    }

    private sealed class RollbackEntryStep : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(context.State.Role == "competitor"
                ? new StepResult.WaitForEvent(Ready, Key) : new StepResult.Completed());
    }

    private sealed class DynamicWaitStep : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(context.State.Typed
                ? new StepResult.WaitForEvent<Payload>(TypedReady, Key)
                : new StepResult.WaitForEvent(Ready, Key));
    }

    // Hold the lane between constructing the terminal snapshot and publishing
    // its detached state. Facade reads can still look up the instance.
    private sealed class PublicationGate : IInstanceRegistry, IDisposable
    {
        private readonly InMemoryInstanceRegistry inner = new();
        private int held;
        internal TaskCompletionSource Entered { get; } = Signal();
        internal ManualResetEventSlim Resume { get; } = new();

        public bool TryGet(InstanceId id, out object? instance)
        {
            var found = inner.TryGet(id, out instance);
            if (instance is IWorkflowInstance runtime && runtime.Lifetime.IsTerminal &&
                Interlocked.Exchange(ref held, 1) == 0)
            {
                Entered.TrySetResult();
                if (!Resume.Wait(Guard, Token)) throw new TimeoutException("terminal state publication was not released");
            }
            return found;
        }

        public void Save<T>(WorkflowInstance<T> instance) => inner.Save(instance);
        public IReadOnlyCollection<object> GetMany(IReadOnlyCollection<InstanceId> ids) => inner.GetMany(ids);
        public IReadOnlyCollection<object> List() => inner.List();
        public bool Remove(InstanceId id) => inner.Remove(id);
        public void Dispose() => Resume.Dispose();
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        internal Host(TimeProvider? clock = null, InstanceExecutionLane? lane = null, BodyGate? gate = null, IInstanceRegistry? storage = null)
        {
            services = new ServiceCollection().AddSingleton(gate ?? new BodyGate()).AddTransient<GateStep>()
                .AddTransient<DynamicWaitStep>().AddTransient<RollbackEntryStep>().AddTransient<FailSiblingStep>().BuildServiceProvider();
            Storage = storage ?? new InMemoryInstanceRegistry();
            Lane = lane ?? new InstanceExecutionLane();
            Engine = new EphemeralWorkflowEngine(clock ?? TimeProvider.System,
                new EphemeralWorkflowEngineOptions { MaxConcurrentExecutionPathsPerInstance = 3 },
                Storage, Lane, services);
            Registry = new EphemeralWorkflowDefinitionRegistry(Engine);
            Router = new EphemeralWorkflowEventRouter(Engine, Registry);
        }
        internal EphemeralWorkflowEngine Engine { get; }
        internal IInstanceRegistry Storage { get; }
        internal InstanceExecutionLane Lane { get; }
        internal EphemeralWorkflowDefinitionRegistry Registry { get; }
        internal EphemeralWorkflowEventRouter Router { get; }
        internal async Task<WorkflowInstanceHandle> Start(EphemeralWorkflowDefinition<string> definition, string role) =>
            (await Registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(role,
                StartIdempotencyKey.Create(Guid.NewGuid().ToString()), Token)).GetHandleOrThrow();
#pragma warning disable xUnit1051 // Drain admitted work independently of the cancelled test observer.
        public async ValueTask DisposeAsync()
        {
            try
            {
                (await Engine.HostLifetime.StopAsync(Timeout.InfiniteTimeSpan, CancellationToken.None)
                    .AsTask().WaitAsync(Guard)).Should().BeOfType<EphemeralHostShutdownResult.Completed>();
            }
            finally { Engine.Dispose(); services.Dispose(); }
        }
#pragma warning restore xUnit1051
    }

    public sealed class State
    {
        public string Role { get; set; } = "";
        public bool Typed { get; set; }
        public int Count { get; set; }
        public int Index { get; set; }
    }
    public sealed record Payload(string Text, List<string> Values);
}
