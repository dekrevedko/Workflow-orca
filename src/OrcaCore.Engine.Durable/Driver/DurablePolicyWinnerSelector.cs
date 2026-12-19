using OrcaCore.Core.Concurrency;

namespace OrcaCore.Engine.Durable.Driver;

/// <summary>Classifies the physical return once. Commit still checks owner and workflow time.</summary>
internal sealed class DurablePolicyWinnerSelector(
    TimeProvider clock,
    DateTimeOffset deadline,
    Action timedOut,
    Func<Exception, bool> preserveCancellation,
    Func<bool>? cancellationPending = null,
    DateTimeOffset? workflowDeadline = null,
    Func<ValueTask<DateTimeOffset>>? readClock = null)
{
    private readonly object gate = new();
    private readonly TaskCompletionSource<bool> decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource workflowExpired = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task WorkflowExpired => workflowExpired.Task;

    private int winner; // pending0, business1, deadline2

    internal async Task<bool> WaitForResultAsync(Task attempt)
    {
        await Task.WhenAny(decision.Task, attempt).ConfigureAwait(false);
        // A prefix wrapper may fail before invocation observation. The same gate also
        // preserves a timeout elected before its notification has been published.
        if (Volatile.Read(ref winner) == 0)
            Elect(await ReadTimeAsync().ConfigureAwait(false), resultAvailable: true, cancellation: false, out _);
        return await decision.Task.ConfigureAwait(false);
    }

    internal ValueTask<DateTimeOffset> ReadTimeAsync() =>
        readClock?.Invoke() ?? ValueTask.FromResult(clock.GetUtcNow());

    internal TimeSpan? OnTimer() => OnTimer(clock.GetUtcNow());

    internal TimeSpan? OnTimer(DateTimeOffset now)
    {
        Elect(now, resultAvailable: false, cancellation: false, out var remaining);
        // A protected retry may still need evidence of physical return. Its workflow
        // budget keeps running even after this attempt's result has been fenced.
        if (Volatile.Read(ref winner) == 2 && workflowDeadline is { } end)
        {
            var next = end - now;
            if (next > TimeSpan.Zero) return next;
            workflowExpired.TrySetResult();
        }
        return remaining;
    }

    internal async ValueTask<T> ObserveAsync<T>(Func<ValueTask<T>> operation, CancellationToken token)
    {
        OnTimer(await ReadTimeAsync().ConfigureAwait(false));
        if (Volatile.Read(ref winner) == 2) throw new OperationCanceledException(token);
        try
        {
            var result = await operation().ConfigureAwait(false);
            if (Volatile.Read(ref winner) == 0)
                Elect(await ReadTimeAsync().ConfigureAwait(false), resultAvailable: true, cancellation: false, out _);
            return result;
        }
        catch (Exception error)
        {
            await ObserveExceptionAsync(error).ConfigureAwait(false);
            throw; // A losing fault is observed by its physical wrapper; never turn it into a result.
        }
    }

    internal void ObserveException(Exception error) =>
        Elect(clock.GetUtcNow(), resultAvailable: true, cancellation: preserveCancellation(error), out _);

    internal async ValueTask ObserveExceptionAsync(Exception error)
    {
        if (Volatile.Read(ref winner) == 0)
            Elect(await ReadTimeAsync().ConfigureAwait(false), resultAvailable: true, cancellation: preserveCancellation(error), out _);
    }

    private bool Elect(DateTimeOffset now, bool resultAvailable, bool cancellation, out TimeSpan? remaining)
    {
        remaining = null;
        bool resultWon;
        lock (gate)
        {
            if (winner != 0) return winner == 1;
            var election = InstanceDecisionOrder.Elect(false, workflowDeadline <= now, false,
                cancellation || cancellationPending?.Invoke() == true, now >= deadline);
            resultWon = election is InstanceDecision.Cancel or InstanceDecision.Result;
            if (!resultAvailable && resultWon)
            {
                // Graceful stop keeps the current body live until physical return.
                // An unelected attempt deadline may no longer interrupt rollback.
                remaining = (election == InstanceDecision.Cancel ? workflowDeadline : deadline) - now;
                return false;
            }
            winner = resultWon ? 1 : 2;
            if (election == InstanceDecision.WorkflowTimeout) workflowExpired.TrySetResult();
        }
        try { if (!resultWon) timedOut(); }
        finally { decision.TrySetResult(resultWon); }
        return resultWon;
    }

}
