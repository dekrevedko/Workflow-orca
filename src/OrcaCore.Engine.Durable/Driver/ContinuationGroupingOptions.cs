namespace OrcaCore.Engine.Durable.Driver;

/// <summary>One immutable set of worker and record limits for a Durable continuation pump.</summary>
internal sealed record ContinuationGroupingOptions(
    int ContinuationWorkerConcurrency,
    int ContinuationMaxRecordsPerInstance,
    int ContinuationExtraRecordLimit,
    int ContinuationMaxRecordsPerClaim)
{
    internal static ContinuationGroupingOptions Default { get; } = new(
        DurableContinuationPump.DefaultMaxDegreeOfParallelism,
        ContinuationMaxRecordsPerInstance: 3,
        ContinuationExtraRecordLimit: 4,
        ContinuationMaxRecordsPerClaim: 8);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ContinuationWorkerConcurrency);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ContinuationMaxRecordsPerInstance);
        ArgumentOutOfRangeException.ThrowIfNegative(ContinuationExtraRecordLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ContinuationExtraRecordLimit, int.MaxValue - ContinuationWorkerConcurrency);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ContinuationMaxRecordsPerClaim);
    }
}
