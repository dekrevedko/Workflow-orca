using OrcaCore.Engine.Durable.Outbox;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Facade;

public sealed class DurableOutputObservationTests : IDisposable
{
    // Only used to bound a deadlock. All workflow and observation time advances explicitly.
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private readonly CancellationTokenSource stopping = new();
    private readonly ObservationClock clock;
    private readonly ServiceProvider storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
    private readonly WorkflowEventContract approval = WorkflowEventContract.Create(EventName.Create("approval"), EventContractVersion.Initial);
    private readonly CorrelationId correlation = CorrelationId.Create("remote-approval");
    private readonly ObservationReads reads;
    private readonly ServiceProvider observer;
    private readonly ServiceProvider writer;
    private readonly CancellationToken token = TestContext.Current.CancellationToken;

    public DurableOutputObservationTests()
    {
        var projections = storage.GetRequiredService<IWorkflowProjectionStore>();
        reads = new ObservationReads(projections);
        clock = new ObservationClock(() => reads.Count);
        observer = CreateHost(reads);
        writer = CreateHost(projections);
    }

    [Fact]
    public async Task DelayedCallbackCannotSignalANewerObservationRound()
    {
        var (local, remote) = await StartWaitingAsync();
        var hub = observer.GetRequiredService<DurableFacadeNotificationHub>();
        var field = typeof(DurableFacadeNotificationHub).GetField(
            nameof(DurableFacadeNotificationHub.InstanceCommitted), BindingFlags.Instance | BindingFlags.NonPublic)!;
        Action<InstanceId>? Subscribers() => (Action<InstanceId>?)field.GetValue(hub);
        var baseline = Subscribers();
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(token);
        var initial = reads.Count;
        clock.HoldNext = true;
        var pending = local.WaitForOutputAsync(cleanup.Token).AsTask();
        try
        {
            await clock.ExpectArmAsync(token);
            var first = clock.Current!;
            clock.Advance(Interval);
            Assert.NotNull(clock.Queued);
            Subscribers()!(local.InstanceId);
            await clock.ExpectArmAsync(token, initial + 2);
            var next = clock.Current!;
            Assert.NotSame(first, next);
            Assert.True(first.Disposed);
            Assert.False(next.Disposed);
            clock.Deliver();
            Assert.False(next.Signal.Task.IsCompleted, "Stale callback signalled the next round");
            Assert.False(pending.IsCompleted);
            Assert.Equal(initial + 2, reads.Count);
            Assert.Equal(2, clock.Arms);

            await ApproveAsync(writer, remote.InstanceId);
            Subscribers()!(local.InstanceId);
            Assert.Equal(42, await pending.WaitAsync(Watchdog, token));
            Assert.Equal(initial + 3, reads.Count);
            Assert.Equal(2, clock.Arms);
            Assert.True(next.Disposed);
            Assert.Equal(baseline, Subscribers());
            Assert.Equal(DateTimeOffset.UnixEpoch + Interval, clock.GetUtcNow());
        }
        finally
        {
            clock.Deliver();
            await cleanup.CancelAsync();
        }
    }

    [Fact]
    public async Task WaitForOutputObservesCompletionCommittedOnlyOnAnotherHostWithinOneSecond()
    {
        var (local, remote) = await StartWaitingAsync();
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var readsBeforeWait = reads.Count;
            var waiting = local.WaitForOutputAsync(cleanup.Token).AsTask();
            // The in-memory projection completes synchronously. The public waiter has read Waiting
            // and yielded before the other host is allowed to commit.
            Assert.Equal(readsBeforeWait + 1, reads.Count);
            Assert.Equal(WorkflowInstanceStatus.Waiting, reads.LastStatus);
            Assert.False(waiting.IsCompleted);
            await ApproveAsync(writer, remote.InstanceId);
            var committed = Assert.IsType<WorkflowOutputResult<int>.Available>(await remote.GetOutputAsync(token));
            Assert.Equal(42, committed.Output);

            clock.Advance(Interval);
            Assert.Equal(42, await waiting.WaitAsync(Watchdog, token));
        }
        finally
        {
            await cleanup.CancelAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalCommitDuringStaleReadWakesImmediately(bool onTimerRecheck)
    {
        var (local, _) = await StartWaitingAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task HoldPendingRead(CancellationToken ct)
        {
            captured.SetResult();
            return release.Task.WaitAsync(ct);
        }

        if (!onTimerRecheck)
        {
            reads.OnNextRead = HoldPendingRead;
        }

        var waiting = local.WaitForOutputAsync(token).AsTask();
        try
        {
            if (onTimerRecheck)
            {
                await clock.ExpectArmAsync(token);
                reads.OnNextRead = HoldPendingRead;
                clock.Advance(Interval);
            }

            await captured.Task.WaitAsync(Watchdog, token);
            Assert.False(waiting.IsCompleted);
            await ApproveAsync(observer, local.InstanceId);
            var beforeRelease = reads.Count;
            release.SetResult();
            Assert.Equal(42, await waiting.WaitAsync(Watchdog, token));
            Assert.Equal(beforeRelease + 1, reads.Count);
            Assert.Equal(DateTimeOffset.UnixEpoch + (onTimerRecheck ? Interval : TimeSpan.Zero), clock.GetUtcNow());
            // A second, already-terminal wait needs only the authoritative query.
            Assert.Equal(42, await local.WaitForOutputAsync(token));
            Assert.Equal(beforeRelease + 2, reads.Count);
            clock.Advance(Interval);
            Assert.Equal(onTimerRecheck ? 1 : 0, clock.Fired);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task SeveralLocalCommitsDuringOnePendingReadCauseOnlyOneEarlyRecheck()
    {
        var (local, remote) = await StartWaitingAsync(approvals: 3);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reads.OnNextRead = ct => release.Task.WaitAsync(ct);
        var waiting = local.WaitForOutputAsync(token).AsTask();
        Assert.Null(reads.OnNextRead);
        try
        {
            await ApproveAsync(observer, local.InstanceId, "first");
            await ApproveAsync(observer, local.InstanceId, "second");
            Assert.Equal(WorkflowInstanceStatus.Waiting, (await remote.GetSnapshotAsync(token)).Status);
            var beforeRelease = reads.Count;
            release.SetResult();
            await clock.ExpectArmAsync(token, afterReads: beforeRelease + 1);
            Assert.Equal(beforeRelease + 1, reads.Count);
            Assert.Equal(0, clock.Fired);

            await ApproveAsync(writer, remote.InstanceId, "third");
            clock.Advance(Interval);
            Assert.Equal(42, await waiting.WaitAsync(Watchdog, token));
            Assert.Equal(beforeRelease + 2, reads.Count);
            Assert.Equal(1, clock.Fired);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task SlowPendingReadAccruesNoTicksAndRearmsFromReadCompletion()
    {
        var (local, remote) = await StartWaitingAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waiting = local.WaitForOutputAsync(caller.Token).AsTask();
        await clock.ExpectArmAsync(token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reads.OnNextRead = ct =>
        {
            captured.SetResult();
            return release.Task.WaitAsync(ct);
        };

        try
        {
            var initialReads = reads.Count;
            clock.Advance(Interval - TimeSpan.FromTicks(1));
            Assert.Equal(initialReads, reads.Count);
            clock.Advance(TimeSpan.FromTicks(1));
            await captured.Task.WaitAsync(Watchdog, token);
            clock.Advance(Interval * 8);
            Assert.Equal(initialReads + 1, reads.Count);
            Assert.Equal(1, clock.Fired);

            release.SetResult();
            await clock.ExpectArmAsync(token);
            Assert.Equal(initialReads + 1, reads.Count);
            clock.Advance(Interval - TimeSpan.FromTicks(1));
            Assert.Equal(initialReads + 1, reads.Count);
            clock.Advance(TimeSpan.FromTicks(1));
            await clock.ExpectArmAsync(token);
            Assert.Equal(initialReads + 2, reads.Count);

            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Watchdog, token));
            clock.Advance(Interval * 8);
            Assert.Equal(initialReads + 2, reads.Count);
            Assert.Equal(2, clock.Fired);
            Assert.Equal(WorkflowInstanceStatus.Waiting, (await remote.GetSnapshotAsync(token)).Status);
        }
        finally
        {
            release.TrySetResult();
            await caller.CancelAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteTerminationAndSubsequentPurgeSurfaceTypedOutcomes(bool purge)
    {
        var (local, remote) = await StartWaitingAsync();
        var waiting = local.WaitForOutputAsync(token).AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.Equal(WorkflowTerminationStatus.Terminated, await remote.TerminateAsync(token));
        if (purge)
        {
            // Retention requires the writer to settle its durable start continuation first.
            await writer.GetRequiredService<DurableContinuationPump>()
                .PumpOnceAsync(new OutboxClaimRequest(16, clock.GetUtcNow(), Interval), token);
            var blocked = await storage.GetRequiredService<IWorkflowProviderMaintenanceStore>()
                .PurgeForMaintenanceAsync(new WorkflowProviderMaintenanceRequest(remote.InstanceId, clock.GetUtcNow()), token);
            Assert.Equal(new WorkflowProviderMaintenanceResult(WorkflowProviderMaintenanceDisposition.Rejected, WorkflowProviderMaintenanceBlocker.PendingOutboxDispatch), blocked);
            await new DurableOutboxPump(writer.GetRequiredService<IWorkflowOutboxStore>(), writer.GetRequiredService<IMessageDispatcher>(), timeProvider: clock)
                .PumpOnceAsync(100, token);
            var result = await storage.GetRequiredService<IWorkflowProviderMaintenanceStore>()
                .PurgeForMaintenanceAsync(new WorkflowProviderMaintenanceRequest(remote.InstanceId, clock.GetUtcNow()), token);
            Assert.Equal(new WorkflowProviderMaintenanceResult(WorkflowProviderMaintenanceDisposition.Purged), result);
        }

        clock.Advance(Interval);
        if (purge)
        {
            var error = await Assert.ThrowsAsync<WorkflowInstanceNotFoundException>(() => waiting.WaitAsync(Watchdog, token));
            Assert.Equal(local.InstanceId, error.InstanceId);
            var stateError = await Assert.ThrowsAsync<WorkflowInstanceNotFoundException>(
                () => local.GetStateAsync<int>(token).AsTask());
            Assert.Equal(local.InstanceId, stateError.InstanceId);
            Assert.Equal("WF-INSTANCE-NOT-FOUND", stateError.Code);
            var missing = await Assert.ThrowsAsync<WorkflowInstanceNotFoundException>(
                () => local.WaitForTerminalAsync(token).AsTask());
            Assert.Equal(local.InstanceId, missing.InstanceId);
        }
        else
        {
            var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => waiting.WaitAsync(Watchdog, token));
            Assert.Equal(WorkflowInstanceStatus.Terminated, error.Status);
        }

        var finalReads = reads.Count;
        clock.Advance(Interval * 3);
        Assert.Equal(finalReads, reads.Count);
        Assert.Equal(1, clock.Fired);
    }

    [Fact]
    public async Task EachCallerRechecksOncePerIntervalAndCancellationOnlyRemovesThatWaiter()
    {
        var (local, remote) = await StartWaitingAsync();
        var initialReads = reads.Count;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = local.WaitForOutputAsync(caller.Token).AsTask();
        var second = local.WaitForOutputAsync(token).AsTask();
        await clock.ExpectArmAsync(token);
        await clock.ExpectArmAsync(token);
        Assert.Equal(initialReads + 2, reads.Count);
        clock.Advance(Interval);
        await clock.ExpectArmAsync(token);
        await clock.ExpectArmAsync(token);
        Assert.Equal(initialReads + 4, reads.Count);

        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Watchdog, token));
        Assert.False(second.IsCompleted);
        Assert.Equal(WorkflowInstanceStatus.Waiting, (await remote.GetSnapshotAsync(token)).Status);
        await ApproveAsync(writer, remote.InstanceId);
        clock.Advance(Interval);
        Assert.Equal(42, await second.WaitAsync(Watchdog, token));
        clock.Advance(Interval * 3);
        Assert.Equal(initialReads + 5, reads.Count);
        Assert.Equal(3, clock.Fired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleRechecksKeepTheHostSubscriptionListStableWithThousandsOfWaiters(bool terminal)
    {
        const int waiterCount = 2048;
        var (local, _) = await StartWaitingAsync();
        var hub = observer.GetRequiredService<DurableFacadeNotificationHub>();
        // The multicast delegate is immutable. Its identity detects churn even if all
        // handlers have been removed and added back by the time the tick settles.
        var subscriptions = typeof(DurableFacadeNotificationHub).GetField(
            nameof(DurableFacadeNotificationHub.InstanceCommitted), BindingFlags.Instance | BindingFlags.NonPublic)!;
        Delegate? Subscribers() => (Delegate?)subscriptions.GetValue(hub);

        var baseline = Subscribers();
        var initialReads = reads.Count;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task Observe() => terminal ? local.WaitForTerminalAsync(caller.Token).AsTask() : local.WaitForOutputAsync(caller.Token).AsTask();
        var waits = Enumerable.Range(0, waiterCount).Select(_ => Observe()).ToArray();
        try
        {
            await clock.ExpectArmsAsync(waiterCount, token);
            var registered = Subscribers();
            Assert.Equal((baseline?.GetInvocationList().Length ?? 0) + waiterCount, registered!.GetInvocationList().Length);
            Assert.Equal(initialReads + waiterCount, reads.Count);

            for (var tick = 1; tick <= 2; tick++)
            {
                clock.Advance(Interval);
                await clock.ExpectArmsAsync(waiterCount, token);
                Assert.Equal(initialReads + (tick + 1) * waiterCount, reads.Count);
                Assert.True(ReferenceEquals(registered, Subscribers()), "An idle refresh changed the host subscription list.");
            }
        }
        finally
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(waits).WaitAsync(Watchdog, token));
        }

        Assert.All(waits, wait => Assert.True(wait.IsCanceled));
        Assert.Equal(0, reads.Outstanding);
        clock.Advance(Interval * 3);
        Assert.Equal(initialReads + 3 * waiterCount, reads.Count);
        Assert.Equal(baseline, Subscribers());
    }

    [Fact]
    public async Task QueryFailureEndsTheWaitAndCallerCanRetry()
    {
        var (local, remote) = await StartWaitingAsync();
        var failure = new IOException("Projection read interrupted.");
        var waiting = local.WaitForOutputAsync(token).AsTask();
        reads.OnNextRead = _ => Task.FromException(failure);
        clock.Advance(Interval);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(Watchdog, token)));
        var finalReads = reads.Count;
        clock.Advance(Interval * 3);
        Assert.Equal(finalReads, reads.Count);
        Assert.Equal(1, clock.Fired);
        await ApproveAsync(writer, remote.InstanceId);
        Assert.Equal(42, await local.WaitForOutputAsync(token));
    }

    [Fact]
    [Trait("AC", "AC-699")]
    public async Task TerminalMemberIsInheritedAndBoundAcrossResultlessStartReplayAndReopen()
    {
        var member = typeof(WorkflowInstanceHandle<int>).GetMethod(nameof(WorkflowInstanceHandle.WaitForTerminalAsync))!;
        Assert.Equal(typeof(WorkflowInstanceHandle), member.DeclaringType);
        Assert.False(member.IsVirtual);
        Assert.True(Assert.Single(member.GetParameters()).IsOptional);
        Assert.Equal(typeof(ValueTask<WorkflowInstanceSnapshot>), member.ReturnType);

        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(WorkflowOutcomeName.Create("accepted")).Build();
        var definition = writer.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var key = StartIdempotencyKey.Create("resultless");
        var start = (await definition.StartOrGetAsync(1, key, token)).GetHandleOrThrow();
        var replay = (await definition.StartOrGetAsync(1, key, token)).GetHandleOrThrow();
        var reopened = await observer.GetRequiredService<IWorkflowDefinitionRegistry>()
            .Register(flow).GetHandleOrThrow().GetInstanceAsync(start.InstanceId, token);
        var expected = await start.GetSnapshotAsync(token);
        Assert.Equal(WorkflowInstanceStatus.Completed, expected.Status);
        Assert.Equal(WorkflowOutcomeName.Create("accepted"), expected.Outcome);
        foreach (var handle in new[] { start, replay, reopened })
            Assert.Equivalent(expected, await handle.WaitForTerminalAsync(token).AsTask().WaitAsync(Watchdog, token), strict: true);

        var before = reads.Count;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reopened.WaitForTerminalAsync(cancelled.Token));
        Assert.Equal(cancelled.Token, error.CancellationToken);
        Assert.Equal(before, reads.Count);
    }

    [Theory]
    [Trait("AC", "AC-699")]
    [InlineData(WorkflowInstanceStatus.Pending, WorkflowInstanceStatus.Completed)]
    [InlineData(WorkflowInstanceStatus.Running, WorkflowInstanceStatus.Failed)]
    [InlineData(WorkflowInstanceStatus.Waiting, WorkflowInstanceStatus.TimedOut)]
    [InlineData(WorkflowInstanceStatus.CancellationRequested, WorkflowInstanceStatus.Cancelled)]
    [InlineData(WorkflowInstanceStatus.Waiting, WorkflowInstanceStatus.Terminated)]
    public async Task OnlyTerminalProjectionsCompleteObservation(WorkflowInstanceStatus pending, WorkflowInstanceStatus final)
    {
        var (local, _) = await StartWaitingAsync();
        reads.Project = row => row with { Status = pending, ActiveWaits = [] };
        var waiting = local.WaitForTerminalAsync(token).AsTask();
        await clock.ExpectArmAsync(token);
        Assert.False(waiting.IsCompleted);
        reads.Project = row => row with
        {
            Status = final, ActiveWaits = [], StreamVersion = null,
            ErrorSummary = final == WorkflowInstanceStatus.Failed ? "TEST: projected failure" : null
        };
        clock.Advance(Interval);
        var result = await waiting.WaitAsync(Watchdog, token);
        Assert.Equal(final, result.Status);
        Assert.Equal(local.InstanceId, result.InstanceId);
        Assert.NotNull(result.CompletedAt);
        if (final == WorkflowInstanceStatus.Failed) Assert.Equal("TEST", result.Failure?.Code);
        Assert.Equivalent(await local.GetSnapshotAsync(token), result, strict: true);
    }

    [Theory]
    [Trait("AC", "AC-700")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothObserversCoalesceMatchingHintsAndRecheckSilentRemoteCommits(bool terminal)
    {
        var (local, remote) = await StartWaitingAsync();
        var hub = observer.GetRequiredService<DurableFacadeNotificationHub>();
        var before = Subscribers(hub);
        var start = reads.Count;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reads.OnNextRead = ct =>
        {
            Assert.NotEqual(before, Subscribers(hub));
            return release.Task.WaitAsync(ct);
        };
        Task waiting = terminal ? local.WaitForTerminalAsync(token).AsTask() : local.WaitForOutputAsync(token).AsTask();
        try
        {
            Assert.Null(reads.OnNextRead);
            var notify = Subscribers(hub)!;
            Assert.Equal(1 + (before?.GetInvocationList().Length ?? 0), notify.GetInvocationList().Length);
            Assert.Equal(1, reads.Outstanding);
            for (var i = 0; i < 100; i++) notify(local.InstanceId);
            clock.Advance(Interval * 10);
            Assert.Equal(start + 1, reads.Count);
            Assert.Equal(0, clock.Fired);
            release.SetResult();
            await clock.ExpectArmAsync(token, afterReads: start + 2);
            Assert.Equal(start + 2, reads.Count);
            notify(InstanceId.Parse(Guid.NewGuid().ToString()));
            Assert.False(clock.Current!.Signal.Task.IsCompleted);
            await ApproveAsync(writer, remote.InstanceId);
            clock.Advance(Interval - TimeSpan.FromMilliseconds(1));
            Assert.False(waiting.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await waiting.WaitAsync(Watchdog, token);
            Assert.Equal(start + 3, reads.Count);
            Assert.Equal(0, reads.Outstanding);
            Assert.Equal(1, clock.Fired);
            Assert.True(clock.Current.Disposed);
            Assert.Equal(before, Subscribers(hub));
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [Trait("AC", "AC-700")]
    [InlineData("caller")]
    [InlineData("stop")]
    [InlineData("dispose")]
    public async Task CancellationDuringSlowTerminalReadCleansUpWhenTheProviderReturns(string reason)
    {
        var (local, remote) = await StartWaitingAsync();
        var hub = observer.GetRequiredService<DurableFacadeNotificationHub>();
        var before = Subscribers(hub);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waiting = local.WaitForTerminalAsync(caller.Token).AsTask();
        await clock.ExpectArmAsync(token);
        await ApproveAsync(writer, remote.InstanceId);
        var captured = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reads.OnNextRead = ct => { captured.SetResult(ct); return release.Task; };
        clock.Advance(Interval);
        try
        {
            var linked = await captured.Task.WaitAsync(Watchdog, token);
            if (reason == "caller") await caller.CancelAsync();
            else if (reason == "stop") await stopping.CancelAsync();
            else await observer.DisposeAsync();
            Assert.True(linked.IsCancellationRequested);
            Assert.False(waiting.IsCompleted);
        }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Watchdog, token));
        if (reason == "caller") Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(before, Subscribers(hub));
        Assert.True(clock.Current!.Disposed);
        var end = reads.Count;
        clock.Advance(Interval * 3);
        Assert.Equal(end, reads.Count);
        Assert.Equal(42, await remote.WaitForOutputAsync(token));
    }

    [Fact]
    [Trait("AC", "AC-700")]
    public async Task TerminalWaitersAreIndependentAndQueryFailuresDoNotLeakSubscriptions()
    {
        var (local, remote) = await StartWaitingAsync();
        var hub = observer.GetRequiredService<DurableFacadeNotificationHub>();
        var before = Subscribers(hub);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var first = local.WaitForTerminalAsync(caller.Token).AsTask();
        var second = local.WaitForTerminalAsync(token).AsTask();
        await clock.ExpectArmsAsync(2, token);
        await caller.CancelAsync();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(Watchdog, token));
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.False(second.IsCompleted);
        var failure = new IOException("failed query");
        reads.OnNextRead = _ => Task.FromException(failure);
        clock.Advance(Interval);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => second.WaitAsync(Watchdog, token)));
        Assert.Equal(before, Subscribers(hub));
        Assert.True(clock.Current!.Disposed);
        Assert.Equal(WorkflowInstanceStatus.Waiting, (await remote.GetSnapshotAsync(token)).Status);

        var retry = local.WaitForTerminalAsync(token).AsTask();
        await clock.ExpectArmAsync(token);
        await ApproveAsync(observer, local.InstanceId);
        var snapshot = await retry.WaitAsync(Watchdog, token);
        Assert.Equal(WorkflowInstanceStatus.Completed, snapshot.Status);
        Assert.Equal(before, Subscribers(hub));
    }

    [Fact]
    [Trait("AC", "AC-700")]
    public async Task MissingProjectionDuringRecheckIsNotRetried()
    {
        var (local, _) = await StartWaitingAsync();
        var hub = observer.GetRequiredService<DurableFacadeNotificationHub>();
        var baseline = Subscribers(hub);
        var wait = local.WaitForTerminalAsync(token).AsTask();
        await clock.ExpectArmAsync(token);
        reads.Hide = true;
        clock.Advance(Interval);
        var missing = await Assert.ThrowsAsync<WorkflowInstanceNotFoundException>(() => wait.WaitAsync(Watchdog, token));
        Assert.Equal(local.InstanceId, missing.InstanceId);
        Assert.Equal(baseline, Subscribers(hub));
        var final = reads.Count;
        clock.Advance(Interval * 3);
        Assert.Equal(final, reads.Count);
    }

    [Fact]
    [Trait("AC", "AC-700")]
    public async Task TokenlessProviderCancellationRetainsCallerIdentity()
    {
        var (local, _) = await StartWaitingAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        reads.OnNextRead = async ct =>
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(() => completion.TrySetCanceled());
            await completion.Task;
        };
        var waiting = local.WaitForTerminalAsync(caller.Token).AsTask();
        Assert.Null(reads.OnNextRead);
        await caller.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Watchdog, token));
        Assert.Equal(caller.Token, error.CancellationToken);
    }

    private static Action<InstanceId>? Subscribers(DurableFacadeNotificationHub hub) =>
        (Action<InstanceId>?)typeof(DurableFacadeNotificationHub).GetField(
            nameof(DurableFacadeNotificationHub.InstanceCommitted), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(hub);

    public void Dispose()
    {
        observer.Dispose();
        stopping.Dispose();
        writer.Dispose();
        storage.Dispose();
    }

    private async Task<(WorkflowInstanceHandle<int> Local, WorkflowInstanceHandle<int> Remote)> StartWaitingAsync(int approvals = 1)
    {
        var builder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(input => input);
        for (var index = 0; index < approvals; index++)
        {
            builder.Wait(approval, _ => correlation);
        }
        var definition = builder.End(state => state.Value + 1).Build();
        var remoteDefinition = writer.GetRequiredService<IWorkflowDefinitionRegistry>()
            .Register(definition).GetHandleOrThrow();
        var remote = (await remoteDefinition.StartOrGetAsync(41, StartIdempotencyKey.Create("remote"), token))
            .GetHandleOrThrow();
        var localDefinition = observer.GetRequiredService<IWorkflowDefinitionRegistry>()
            .Register(definition).GetHandleOrThrow();
        return (await localDefinition.GetInstanceAsync(remote.InstanceId, token), remote);
    }

    private async Task ApproveAsync(ServiceProvider host, InstanceId id, string eventId = "approved")
    {
        var message = WorkflowInboundEvent.Create(approval, EventId.Create(eventId), correlation,
            null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(id));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
            await host.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token));
    }

    private ServiceProvider CreateHost(IWorkflowProjectionStore projections)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (ReferenceEquals(projections, reads))
            services.AddSingleton(_ => new DurableFacadeNotificationHub(stopping.Token));
        services.AddSingleton<TimeProvider>(clock);
        services.AddOrcaCoreInMemoryDurableProvider();
        var shared = storage.GetRequiredService<IWorkflowEventStore>();
        services.AddSingleton(shared.GetType(), shared);
        services.AddSingleton(shared);
        services.AddSingleton(storage.GetRequiredService<IWorkflowInboxStore>());
        services.AddSingleton(storage.GetRequiredService<IWorkflowOutboxStore>());
        services.AddSingleton(storage.GetRequiredService<IWorkflowStartIdempotencyStore>());
        services.AddSingleton(projections);
        services.AddOrcaCoreEventReader(approval);
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions
                { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions
                { PartitionId = ResourceGovernancePartitionId.Create("observation"), Pools = [] }
        });
        return services.BuildServiceProvider();
    }

    private sealed class ObservationClock(Func<int> readCount) : TimeProvider
    {
        private readonly Clock clock = new(DateTimeOffset.UnixEpoch);
        private readonly Channel<(TimeSpan Due, TimeSpan Period, int Reads)> armed =
            Channel.CreateUnbounded<(TimeSpan, TimeSpan, int)>();
        private int fired;
        internal int Fired => Volatile.Read(ref fired);
        internal void Advance(TimeSpan by) => clock.Advance(by);
        public override DateTimeOffset GetUtcNow() => clock.Now;
        public override long GetTimestamp() => clock.TimeProvider.GetTimestamp();
        public override long TimestampFrequency => clock.TimeProvider.TimestampFrequency;

        internal async Task ExpectArmsAsync(int count, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(Watchdog);
            for (var i = 0; i < count; i++)
            {
                var timer = await armed.Reader.ReadAsync(deadline.Token);
                Assert.Equal((Interval, Timeout.InfiniteTimeSpan), (timer.Due, timer.Period));
            }
        }

        internal async Task ExpectArmAsync(CancellationToken token, int afterReads = 0)
        {
            while (true)
            {
                var timer = await armed.Reader.ReadAsync(token).AsTask().WaitAsync(Watchdog, token);
                Assert.Equal((Interval, Timeout.InfiniteTimeSpan), (timer.Due, timer.Period));
                if (timer.Reads >= afterReads) return;
            }
        }

        internal sealed class Arm(ITimer inner, TaskCompletionSource signal) : ITimer
        {
            internal TaskCompletionSource Signal { get; } = signal;
            internal bool Disposed { get; private set; }
            public bool Change(TimeSpan due, TimeSpan period) => inner.Change(due, period);
            public void Dispose() { inner.Dispose(); Disposed = true; }
            public async ValueTask DisposeAsync() { await inner.DisposeAsync(); Disposed = true; }
        }

        internal bool HoldNext { get; set; }
        internal Action? Queued { get; private set; }
        internal Arm? Current { get; private set; }
        private int arms;
        internal int Arms => Volatile.Read(ref arms);
        internal void Deliver()
        {
            var deliver = Queued;
            Queued = null;
            deliver?.Invoke();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            bool hold = HoldNext;
            HoldNext = false;
            var timer = clock.TimeProvider.CreateTimer(timerState =>
            {
                Interlocked.Increment(ref fired);
                if (hold) Queued = () => callback(timerState);
                else callback(timerState);
            }, state, dueTime, period);
            ITimer result = timer;
            if (state is TaskCompletionSource signal)
                result = Current = new Arm(timer, signal);
            Interlocked.Increment(ref arms);
            armed.Writer.TryWrite((dueTime, period, readCount()));
            return result;
        }
    }

    private sealed class ObservationReads(IWorkflowProjectionStore store) : IWorkflowProjectionStore
    {
        private int count;
        private int outstanding;
        internal int Outstanding => Volatile.Read(ref outstanding);
        private Func<CancellationToken, Task>? onNextRead;
        internal int Count => Volatile.Read(ref count);
        internal bool Hide { get; set; }
        internal Func<WorkflowProjectionSnapshot, WorkflowProjectionSnapshot>? Project { get; set; }
        internal WorkflowInstanceStatus? LastStatus { get; private set; }
        internal Func<CancellationToken, Task>? OnNextRead
        {
            get => Volatile.Read(ref onNextRead);
            set => Volatile.Write(ref onNextRead, value);
        }

        public async Task<Option<WorkflowProjectionSnapshot>> GetAsync(InstanceId id, CancellationToken token)
        {
            Interlocked.Increment(ref outstanding);
            try
            {
                var result = await store.GetAsync(id, token);
                if (Hide) result = Option<WorkflowProjectionSnapshot>.None;
                if (result.HasValue && Project is not null) result = Option<WorkflowProjectionSnapshot>.Some(Project(result.Value));
                Interlocked.Increment(ref count);
                LastStatus = result.HasValue ? result.Value.Status : null;
                if (Interlocked.Exchange(ref onNextRead, null) is { } hook)
                {
                    await hook(token);
                }
                return result;
            }
            finally { Interlocked.Decrement(ref outstanding); }
        }

        public Task ApplyAsync(IReadOnlyList<ProjectionWrite> writes, CancellationToken token)
            => store.ApplyAsync(writes, token);

        public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
            DefinitionId? definitionId, EventName name, CorrelationId correlation, CancellationToken token)
            => store.FindActiveWaitsAsync(definitionId, name, correlation, token);

        public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(CancellationToken token)
            => store.ListLeaseRecoveryCandidatesAsync(token);
    }
}
