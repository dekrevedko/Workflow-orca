using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Ephemeral.Execution;

namespace OrcaCore.Engine.Ephemeral.Timers;

internal sealed class EphemeralTimerService(TimeProvider timeProvider) : IDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(100);
    private readonly List<ScheduledTimer> scheduledTimers = [];
    private readonly HashSet<Guid> claimedTimerTokens = [];
    private readonly object gate = new();
    private Func<InstanceId, CancellationToken, Task>? dispatchDueAsync;
    private readonly HashSet<InstanceId> dispatching = [];
    private int activeDispatches;
    private int disposed;

    internal bool IsDispatching { get { lock (gate) return activeDispatches != 0; } }
    internal global::OrcaCore.Hosting.EphemeralHostLifetime? HostLifetime { get; set; }

    internal void SetDueDispatcher(Func<InstanceId, CancellationToken, Task> dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (Interlocked.CompareExchange(ref dispatchDueAsync, dispatcher, null) is not null)
        {
            throw new InvalidOperationException("The ephemeral timer dispatcher is already configured.");
        }
    }

    internal ScheduledTimer Schedule(
        InstanceId instanceId,
        TimeSpan delay,
        Func<DateTimeOffset, CancellationToken, Task<EphemeralWorkflowInstanceSnapshot>> fireAsync,
        DateTimeOffset? absoluteDeadline = null)
    {
        ArgumentNullException.ThrowIfNull(fireAsync);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        var scheduledTimer = new ScheduledTimer(
            Guid.CreateVersion7(),
            instanceId,
            absoluteDeadline ?? timeProvider.GetUtcNow().Add(delay),
            fireAsync);
        scheduledTimer.AttachClockTimer(timeProvider.CreateTimer(
            state => ((EphemeralTimerService)state!).SignalDue(scheduledTimer.InstanceId, scheduledTimer),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan));
        lock (gate)
        {
            scheduledTimers.Add(scheduledTimer);
        }

        if (absoluteDeadline.HasValue) delay = scheduledTimer.FireAt - timeProvider.GetUtcNow();
        scheduledTimer.Rearm(delay > TimeSpan.Zero ? delay : TimeSpan.Zero);

        return scheduledTimer;
    }

    internal void Cancel(ScheduledTimer scheduledTimer)
    {
        lock (gate)
        {
            scheduledTimers.RemoveAll(timer => timer.Token == scheduledTimer.Token);
            claimedTimerTokens.Remove(scheduledTimer.Token);
        }

        scheduledTimer.Dispose();
    }

    internal void Complete(ScheduledTimer scheduledTimer)
    {
        lock (gate)
        {
            scheduledTimers.RemoveAll(timer => timer.Token == scheduledTimer.Token);
            claimedTimerTokens.Remove(scheduledTimer.Token);
        }

        scheduledTimer.Dispose();
    }

    internal void CancelInstance(InstanceId instanceId)
    {
        ScheduledTimer[] cancelled;
        lock (gate)
        {
            cancelled = scheduledTimers.Where(timer => timer.InstanceId.Equals(instanceId)).ToArray();
            scheduledTimers.RemoveAll(timer => timer.InstanceId.Equals(instanceId));
            foreach (var timer in cancelled) claimedTimerTokens.Remove(timer.Token);
        }
        foreach (var timer in cancelled) timer.Dispose();
    }

    // A claim only authorizes queueing. UTC can move backwards, or a competing
    // turn can cancel the position before the reader gets to it.
    internal bool TryBeginFiring(ScheduledTimer timer, DateTimeOffset observedAt)
    {
        lock (gate)
        {
            if (disposed != 0 || !claimedTimerTokens.Contains(timer.Token)) return false;
            if (observedAt >= timer.FireAt) return true;
            claimedTimerTokens.Remove(timer.Token);
            timer.WakeConsumed = false;
        }

        timer.Rearm(TimeSpan.FromMilliseconds(Math.Ceiling((timer.FireAt - observedAt).TotalMilliseconds)));
        return false;
    }

    internal void Release(ScheduledTimer scheduledTimer)
    {
        lock (gate)
        {
            claimedTimerTokens.Remove(scheduledTimer.Token);
        }
    }

    internal IReadOnlyList<ScheduledTimer> ClaimDueTimers(InstanceId? owner = null)
    {
        var now = timeProvider.GetUtcNow();
        lock (gate)
        {
            var due = scheduledTimers
                .Where(timer => (owner is null || timer.InstanceId.Equals(owner)) && timer.FireAt <= now && !claimedTimerTokens.Contains(timer.Token))
                .OrderBy(timer => timer.FireAt)
                .ToArray();

            if (due.Length == 0)
            {
                return [];
            }

            foreach (var timer in due)
            {
                claimedTimerTokens.Add(timer.Token);
                timer.NotifyDue();
            }

            return due;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        ScheduledTimer[] timers;
        lock (gate)
        {
            timers = [.. scheduledTimers];
            scheduledTimers.Clear();
            claimedTimerTokens.Clear();
        }

        foreach (var timer in timers)
        {
            timer.Dispose();
        }
    }

    private void SignalDue(InstanceId owner, ScheduledTimer? signal = null)
    {
        global::OrcaCore.Hosting.EphemeralHostLifetime.Lease? ownership = null;
        if (HostLifetime is { } host && !host.TryEnterCallback(out ownership)) return;
        // A one-shot callback may precede its UTC deadline. Restore its wakeup
        // before coalescing dispatches, even when another timer owns the pump.
        // Round up so sub-millisecond remainders cannot spin on a zero delay.
        if (signal is not null && Volatile.Read(ref disposed) == 0)
        {
            try
            {
                var remaining = signal.FireAt - timeProvider.GetUtcNow();
                if (remaining > TimeSpan.Zero)
                {
                    signal.Rearm(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)));
                    ownership?.Dispose();
                    return;
                }
            }
            catch (Exception)
            {
                HostLifetime?.Fault();
                ownership?.Dispose();
                return;
            }
        }
        signal?.NotifyDue();
        // Coalesce wakeups only for the owning instance. A resumed step can
        // hold its own lane indefinitely without blocking unrelated timers.
        bool admitted;
        lock (gate)
        {
            if (signal is not null) signal.WakeConsumed = true;
            admitted = disposed == 0 && dispatchDueAsync is not null && dispatching.Add(owner);
            if (admitted) activeDispatches++;
        }
        if (!admitted)
        {
            ownership?.Dispose();
            return;
        }

        _ = DispatchDueSafelyAsync(owner, ownership);
    }

    private async Task DispatchDueSafelyAsync(InstanceId owner, IDisposable? ownership)
    {
        var failed = false;
        try
        {
            await dispatchDueAsync!(owner, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            failed = true;
        }
        finally
        {
            try
            {
                // A successor can claim this owner while we restore one-shot wakeups.
                // Count both dispatches until each finishes its own handoff.
                lock (gate) dispatching.Remove(owner);
                if (Volatile.Read(ref disposed) == 0 && RestoreWakeups(owner, failed)) SignalDue(owner);
            }
            catch (Exception) { HostLifetime?.Fault(); }
            finally
            {
                lock (gate) activeDispatches--;
                ownership?.Dispose();
            }
        }
    }

    private bool RestoreWakeups(InstanceId owner, bool failed)
    {
        var now = timeProvider.GetUtcNow();
        var dispatch = false;
        List<(ScheduledTimer Timer, TimeSpan Delay)>? pending = null;
        lock (gate)
        {
            foreach (var timer in scheduledTimers)
            {
                if (!timer.InstanceId.Equals(owner) || claimedTimerTokens.Contains(timer.Token)) continue;
                // UTC can move backwards between the signal and the claim.
                // Even coalesced callbacks have consumed their one-shot wake.
                var remaining = timer.FireAt - now;
                if (remaining > TimeSpan.Zero && !timer.WakeConsumed) continue;
                if (remaining <= TimeSpan.Zero && !failed)
                {
                    dispatch = true;
                    continue;
                }
                timer.WakeConsumed = false;
                (pending ??= []).Add((timer, remaining > TimeSpan.Zero
                    ? TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)) : RetryDelay));
            }
        }

        if (pending is not null)
            foreach (var (timer, delay) in pending) timer.Rearm(delay);
        return dispatch;
    }
}

internal sealed class ScheduledTimer(
    Guid token,
    InstanceId instanceId,
    DateTimeOffset fireAt,
    Func<DateTimeOffset, CancellationToken, Task<EphemeralWorkflowInstanceSnapshot>> fireAsync) : IDisposable
{
    private ITimer? clockTimer;
    private TaskCompletionSource? dueSignal;

    internal Guid Token { get; } = token;

    internal bool WakeConsumed { get; set; } // Protected by the scheduling gate.

    internal InstanceId InstanceId { get; } = instanceId;

    internal DateTimeOffset FireAt { get; } = fireAt;

    internal Func<DateTimeOffset, CancellationToken, Task<EphemeralWorkflowInstanceSnapshot>> FireAsync { get; } = fireAsync;

    // A timer pump may already be inside its owner's interpreter. A detached
    // invocation must receive the same absolute wake without a second clock timer.
    // Only the reader subscribes. Both manual and automatic claims may signal it.
    internal Task ObserveDue(TimeProvider clock)
    {
        var current = Volatile.Read(ref dueSignal);
        if (current is not null && !current.Task.IsCompleted) return current.Task;
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref dueSignal, next);
        var remaining = FireAt - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) next.TrySetResult();
        else if (current is not null) // UTC moved back after a notification.
            Rearm(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)));
        return next.Task;
    }

    internal void NotifyDue() => Volatile.Read(ref dueSignal)?.TrySetResult();

    internal void AttachClockTimer(ITimer timer)
    {
        ArgumentNullException.ThrowIfNull(timer);
        if (Interlocked.CompareExchange(ref clockTimer, timer, null) is not null)
        {
            timer.Dispose();
            throw new InvalidOperationException("The scheduled timer is already armed.");
        }
    }

    internal void Rearm(TimeSpan dueTime) =>
        Volatile.Read(ref clockTimer)?.Change(ExecutionDeadline.NextWake(dueTime), Timeout.InfiniteTimeSpan);

    public void Dispose() => Interlocked.Exchange(ref clockTimer, null)?.Dispose();
}
