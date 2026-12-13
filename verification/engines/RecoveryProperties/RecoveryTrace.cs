using FsCheck;
using FsCheck.Fluent;

namespace OrcaCore.Verification.RecoveryProperties;

internal enum RestartPoint
{
    BeforeIngress,
    AfterWaitMatch,
    AfterRetryScheduled
}

internal sealed record RecoveryTrace(RestartPoint Restart, int RetrySeconds, int Duplicates, bool Cancel)
{
    internal static Arbitrary<RecoveryTrace> Arbitrary { get; } = Arb.From(
        from restart in Gen.Elements(Enum.GetValues<RestartPoint>())
        from seconds in Gen.Choose(1, 30)
        from duplicates in Gen.Choose(1, 5)
        from cancel in Gen.Elements(false, true)
        select new RecoveryTrace(restart, seconds, duplicates, cancel),
        Shrink);

    private static IEnumerable<RecoveryTrace> Shrink(RecoveryTrace trace)
    {
        if (trace.Restart != RestartPoint.AfterRetryScheduled)
            yield return trace with { Restart = RestartPoint.AfterRetryScheduled };
        if (trace.RetrySeconds != 1)
            yield return trace with { RetrySeconds = 1 };
        if (trace.Duplicates != 1)
            yield return trace with { Duplicates = 1 };
        if (trace.Cancel)
            yield return trace with { Cancel = false };
    }
}
