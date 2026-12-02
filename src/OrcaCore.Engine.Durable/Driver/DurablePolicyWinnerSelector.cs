namespace OrcaCore.Engine.Durable.Driver;

/// <summary>Elects once at author-result observation, before state capture or provider I/O.</summary>
internal sealed class DurablePolicyWinnerSelector(
    TimeProvider clock,
    DateTimeOffset deadline,
    Action timedOut,
    Func<Exception, bool> preserveCancellation)
{
    private readonly object gate = new();
    private readonly TaskCompletionSource<bool> decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int winner; // pending0, business1, deadline2

    internal async Task<bool> WaitForResultAsync(Task attempt)
    {
        await Task.WhenAny(decision.Task, attempt).ConfigureAwait(false);
        // A prefix wrapper may fail before invocation observation. The same gate also
        // preserves a timeout elected before its notification has been published.
        if (!decision.Task.IsCompleted) Elect(resultAvailable: true, cancellation: false, out _);
        return await decision.Task.ConfigureAwait(false);
    }

    internal TimeSpan? OnTimer()
    {
        Elect(resultAvailable: false, cancellation: false, out var remaining);
        return remaining;
    }

    internal async ValueTask<T> ObserveAsync<T>(Func<ValueTask<T>> operation, CancellationToken token)
    {
        OnTimer();
        if (Volatile.Read(ref winner) == 2) throw new OperationCanceledException(token);
        try
        {
            var result = await operation().ConfigureAwait(false);
            Elect(resultAvailable: true, cancellation: false, out _);
            return result;
        }
        catch (Exception error)
        {
            ObserveException(error);
            throw; // A losing fault is observed by its physical wrapper; never turn it into a result.
        }
    }

    internal void ObserveException(Exception error) =>
        Elect(resultAvailable: true, cancellation: preserveCancellation(error), out _);

    private bool Elect(bool resultAvailable, bool cancellation, out TimeSpan? remaining)
    {
        remaining = null;
        bool resultWon;
        lock (gate)
        {
            if (winner != 0) return winner == 1;
            var now = clock.GetUtcNow();
            var expired = now >= deadline;
            if (!resultAvailable && !expired) { remaining = deadline - now; return false; }
            resultWon = cancellation || !expired;
            winner = resultWon ? 1 : 2;
        }
        try { if (!resultWon) timedOut(); }
        finally { decision.TrySetResult(resultWon); }
        return resultWon;
    }

}
