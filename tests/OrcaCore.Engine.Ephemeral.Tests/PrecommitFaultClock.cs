namespace OrcaCore.Engine.Ephemeral.Tests;

// Simulate an infrastructure failure on the next speculative delay. A thrown
// application predicate now settles the workflow and is never replayed.
internal sealed class PrecommitFaultClock(TimeProvider inner) : TimeProvider
{
    private readonly AsyncLocal<bool> fail = new();

    internal void FailNextRead() => fail.Value = true;

    public override DateTimeOffset GetUtcNow()
    {
        if (!fail.Value) return inner.GetUtcNow();
        fail.Value = false;
        throw new InvalidOperationException("precommit clock unavailable");
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        inner.CreateTimer(callback, state, dueTime, period);
}
