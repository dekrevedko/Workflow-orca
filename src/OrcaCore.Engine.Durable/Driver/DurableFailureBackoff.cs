namespace OrcaCore.Engine.Durable.Driver;

/// <summary>Bounded delay arithmetic shared by independently configured failure policies.</summary>
internal static class DurableFailureBackoff
{
    internal static TimeSpan Maximum { get; } = TimeSpan.FromMinutes(1);

    internal static TimeSpan ForAttempt(TimeSpan initial, int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initial, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);

        // Stop doubling at the cap even if a persisted failure count is very large.
        // Each multiplication starts below one minute, so it cannot overflow.
        var ticks = initial.Ticks;
        while (attempt > 1 && ticks < Maximum.Ticks)
        {
            ticks *= 2;
            attempt--;
        }

        return TimeSpan.FromTicks(Math.Min(ticks, Maximum.Ticks));
    }
}
