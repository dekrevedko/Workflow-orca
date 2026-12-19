namespace OrcaCore.Core.Execution;

internal static class ExecutionDeadline
{
    internal static DateTimeOffset? Earliest(DateTimeOffset? workflow, DateTimeOffset? step) =>
        workflow is null || step < workflow ? step : workflow;

    // A platform one-shot timer accepts at most uint.MaxValue - 1 milliseconds.
    // Callers keep the absolute deadline and recheck it on each wake.
    private static readonly TimeSpan MaximumWake = TimeSpan.FromMilliseconds(uint.MaxValue - 1d);

    internal static TimeSpan NextWake(TimeSpan remaining) =>
        remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining > MaximumWake ? MaximumWake : remaining;
}
