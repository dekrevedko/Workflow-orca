using Microsoft.Coyote.Specifications;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Ephemeral;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Engine.Ephemeral.Governance;
using OrcaCore.Hosting;

namespace OrcaCore.Verification.CoyoteProbe;

internal enum ShutdownSchedule
{
    ResidentLane,
    ContinuationRunning,
    ContinuationCommitted,
    ContinuationPolling,
    ContinuationHostDrain,
    ConcurrentEviction,
    EvictedBeforeStop
}

internal static class OwnershipSchedules
{
    private static readonly InstanceId Id = InstanceId.Parse("0190f57c-6e62-7a10-8234-220ad176aaaf");
    private static readonly DefinitionId Definition = DefinitionId.Parse("0190f57c-6e62-7a10-8234-220ad176aaae");
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;

    internal static async Task<(bool ContinuationFirst, int LaneEvictions)> ShutdownAsync(ShutdownSchedule schedule)
    {
        var admitted = schedule == ShutdownSchedule.ContinuationRunning;
        var committed = schedule is ShutdownSchedule.ContinuationCommitted or ShutdownSchedule.ContinuationPolling
            or ShutdownSchedule.ContinuationHostDrain;
        var holdLane = schedule == ShutdownSchedule.ResidentLane || committed || admitted;
        var enteredContinuation = Signal();
        var releaseContinuation = Signal();
        var laneEntered = Signal();
        var releaseLane = Signal();
        var bothQueued = Signal();
        var continuationSubmitted = Signal();
        var shutdownStarted = Signal();
        var continuationFinished = Signal();
        var releaseProducer = Signal();
        int enqueued = 0;
        int evictions = 0;
        var firstEviction = Signal();
        var terminalCommitted = Signal();
        var lane = new InstanceExecutionLane(onWorkItemEnqueued: _ =>
        {
            // The committed case parks the same reader a second time.
            if (Interlocked.Increment(ref enqueued) == (committed ? 4 : 3))
                bothQueued.SetResult();
        }, onLaneEvicted: _ =>
        {
            if (Interlocked.Increment(ref evictions) == 1)
                firstEviction.SetResult();
        });
        var registry = new InMemoryInstanceRegistry();
        using var engine = new EphemeralWorkflowEngine(TimeProvider.System, registry, lane);
        var host = engine.HostLifetime;
        var instance = Accept(engine, registry);
        engine.InstanceCommitted += _ => terminalCommitted.SetResult();
        var scheduler = new YieldContinuationScheduler(lane);
        var blocker = lane.RunAsync(Id, async _ =>
        {
            laneEntered.SetResult();
            await releaseLane.Task;
        }, CancellationToken.None);
        await laneEntered.Task;

        int resumes = 0, commits = 0;
        var producer = instance.Lifetime.RunAsync(EphemeralWorkKind.ResourceContinuation, async () =>
        {
            await Task.Yield();
            var continuation = scheduler.ResumeAsync(instance, Id, _ =>
            {
                Specification.Assert(!instance.Lifetime.IsTerminal, "A continuation ran after the terminal fence.");
                resumes++;
                if (!admitted) return Task.CompletedTask;
                enteredContinuation.SetResult();
                return releaseContinuation.Task;
            }, snapshot =>
            {
                Specification.Assert(!instance.Lifetime.IsTerminal && snapshot.Status == WorkflowInstanceStatus.Running,
                    "The continuation committed a terminal snapshot.");
                commits++;
            }, CancellationToken.None);
            continuationSubmitted.SetResult();
            try
            {
                var snapshot = await continuation;
                var expected = commits == 1 ? WorkflowInstanceStatus.Running : WorkflowInstanceStatus.Cancelled;
                Specification.Assert(snapshot.Status == expected,
                    "The scheduler returned a snapshot inconsistent with continuation execution.");
            }
            finally { continuationFinished.SetResult(); }
            await releaseProducer.Task;
        });
        var stopping = Task.Run(async () =>
        {
            if (admitted)
                await enteredContinuation.Task;
            if (committed)
                await continuationFinished.Task;
            if (schedule == ShutdownSchedule.EvictedBeforeStop)
                await firstEviction.Task;
            var observation = host.StopAsync(TimeSpan.Zero);
            shutdownStarted.SetResult();
            return await observation;
        });

        // With both messages waiting, stop has priority. The complementary
        // cut admits the continuation and parks it until stop is enqueued.
        if (schedule == ShutdownSchedule.ResidentLane)
        {
            await bothQueued.Task;
        }
        else
        {
            await continuationSubmitted.Task;
            if (schedule == ShutdownSchedule.ConcurrentEviction)
                await shutdownStarted.Task;
        }
        // A second blocker keeps this cut on the resident lane after the
        // continuation returns and until shutdown has enqueued its control.
        var parked = committed ? lane.RunAsync(Id, _ => bothQueued.Task, CancellationToken.None) : Task.CompletedTask;
        releaseLane.SetResult();
        if (admitted)
        {
            await bothQueued.Task;
            releaseContinuation.SetResult();
        }
        await blocker;
        await parked;
        await continuationFinished.Task;
        await terminalCommitted.Task;
        Specification.Assert(await stopping is EphemeralHostShutdownResult.Incomplete
            { Reason: EphemeralHostShutdownIncompleteReason.DeadlineElapsed },
            "The initial shutdown observation had an unexpected disposition.");
        Specification.Assert(await host.StopAsync(TimeSpan.Zero) is EphemeralHostShutdownResult.Incomplete
            { Reason: EphemeralHostShutdownIncompleteReason.DeadlineElapsed, PendingWorkCount: > 0 },
            "Shutdown completed with the handoff producer still owning work.");
        Specification.Assert(!instance.Lifetime.FinalSettlement.IsCompleted,
            "The producer did not keep the terminal instance owned.");
        releaseProducer.SetResult();
        await producer;
        // Wait for real instance settlement before observing host retirement.
        // The polling diagnostic skips this wait, and the host-drain
        // diagnostic waits on the host's retirement notification as well.
        if (schedule is ShutdownSchedule.ContinuationCommitted or ShutdownSchedule.ContinuationHostDrain)
            await instance.Lifetime.FinalSettlement;
        var poll = holdLane && schedule != ShutdownSchedule.ContinuationHostDrain;
        var completed = await host.StopAsync(poll ? TimeSpan.Zero : Timeout.InfiniteTimeSpan);
        for (var attempt = 0; attempt < 100 && completed is EphemeralHostShutdownResult.Incomplete; attempt++)
        {
            await Task.Yield();
            completed = await host.StopAsync(TimeSpan.Zero);
        }
        if (completed is EphemeralHostShutdownResult.Incomplete incomplete)
            Specification.Assert(false,
                $"Shutdown did not reach stable zero. {incomplete.Reason}, {incomplete.PendingWorkCount} pending, " +
                $"instance {instance.ToSnapshot().Status}, settled {instance.Lifetime.FinalSettlement.IsCompleted}, {lane.ActiveLaneCount} lanes.");
        Specification.Assert(instance.ToSnapshot().Status == WorkflowInstanceStatus.Cancelled, "Shutdown left an active instance.");
        Specification.Assert(resumes == commits && commits <= 1, "Continuation committed more than once or without resuming.");
        Specification.Assert(instance.Lifetime.FinalSettlement.IsCompleted && lane.ActiveLaneCount == 0,
            "Shutdown left instance or lane ownership.");
        Specification.Assert(!host.TryEnterCallback(out _), "Shutdown admitted a late callback.");
        Specification.Assert(evictions is 1 or 2, "Shutdown did not retire the expected lane lifetimes.");
        if (schedule == ShutdownSchedule.EvictedBeforeStop)
            Specification.Assert(commits == 1 && evictions == 2,
                "Expected a committed continuation and distinct lane lifetimes before and during shutdown.");
        return (commits == 1, evictions);
    }

    internal static async Task<bool> CancellationAsync()
    {
        var lane = new InstanceExecutionLane();
        var registry = new InMemoryInstanceRegistry();
        using var engine = new EphemeralWorkflowEngine(TimeProvider.System, registry, lane);
        var instance = Accept(engine, registry);
        var ownership = instance.Lifetime.Own();
        var execution = Task.Run(CompleteOnLaneAsync);
        var cancellation = Task.Run(() => engine.RequestCancellationAsync(Id, CancellationToken.None));
        await execution;
        ownership.Dispose();
        var disposition = await cancellation;
        await instance.Lifetime.FinalSettlement;

        var cancellationWon = disposition == WorkflowCancellationRequestStatus.Requested;
        var snapshot = instance.ToSnapshot();
        Specification.Assert(cancellationWon
            ? snapshot.Status == WorkflowInstanceStatus.Cancelled && instance.IsCancellationRequested
            : disposition == WorkflowCancellationRequestStatus.AlreadyTerminal &&
                snapshot.Status == WorkflowInstanceStatus.Completed && !instance.IsCancellationRequested,
            "Cancellation disposition disagreed with the single terminal outcome.");
        Specification.Assert(snapshot.LifecycleEvents.Count(entry => entry.EventName is "InstanceCompleted" or "InstanceCancelled") == 1,
            "Cancellation race published multiple or no terminal transitions.");
        return cancellationWon;

        async Task CompleteOnLaneAsync()
        {
            await lane.RunAsync(Id, async _ =>
            {
                await Task.Yield();
                instance.Complete(null, Now);
            }, CancellationToken.None);
        }
    }

    internal static async Task<bool> CapacityAsync()
    {
        const string pool = "shared";
        var governance = new ResourceGovernanceCoordinator(new EphemeralWorkflowEngineOptions
        {
            TransientPools = new Dictionary<string, int> { [pool] = 1 }
        });
        Specification.Assert(governance.TryEnterStep(null, pool, out var predecessor), "Initial slot grant failed.");
        var physical = Signal();
        var release = predecessor.RetainUntil(physical.Task);
        bool logicalBeforePhysical = false;
        var logical = Task.Run(async () =>
        {
            logicalBeforePhysical = !physical.Task.IsCompleted;
            await predecessor.DisposeAsync();
            var activeSlots = governance.Snapshot().Single().ActiveSlots;
            if (!physical.Task.IsCompleted)
                Specification.Assert(activeSlots == 1,
                    "Logical disposal released capacity before physical completion.");
        });
        var complete = Task.Run(() => { physical.SetResult(); });
        await logical;
        await complete;
        await release;
        Specification.Assert(governance.Snapshot().Single().ActiveSlots == 0, "Physical settlement leaked capacity.");
        Specification.Assert(governance.TryEnterStep(null, pool, out var successor), "Settled capacity could not be reused.");
        await predecessor.DisposeAsync();
        Specification.Assert(governance.Snapshot().Single().ActiveSlots == 1, "An old disposal affected the successor's slot.");
        await successor.DisposeAsync();
        Specification.Assert(governance.Snapshot().Single().ActiveSlots == 0, "Successor did not release its slot.");
        return logicalBeforePhysical;
    }

    private static WorkflowInstance<string> Accept(EphemeralWorkflowEngine engine, InMemoryInstanceRegistry registry)
    {
        var instance = new WorkflowInstance<string>(Id, Definition, DefinitionVersion.Initial, "input", Now);
        instance.Lifetime.Initialize(() => registry.Remove(Id), null, engine.Retention);
        registry.Save(instance);
        Specification.Assert(instance.Lifetime.TryAccept(CancellationToken.None), "Probe instance was not accepted.");
        return instance;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
