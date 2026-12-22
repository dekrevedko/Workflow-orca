using OrcaCore.Engine.Durable.Driver;

namespace OrcaCore.Hosting;

internal static class DurableOperationalDefaults
{
    internal static readonly TimeSpan StuckDetectionThreshold = TimeSpan.FromMinutes(5);
}

// Scalar value equality includes masked limits. Configuration never leaks into
// persisted definitions, contract identity or the worker capability snapshot.
internal sealed record DurableWorkerPolicy
{
    internal static readonly TimeSpan CleanupAllowance = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan MaximumScanInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaximumTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    internal TimeSpan OutboxPumpInterval { get; init; } = TimeSpan.FromSeconds(1);
    internal int OutboxPumpBatchSize { get; init; } = 100;
    internal TimeSpan OutboxClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan ContinuationPumpInterval { get; init; } = TimeSpan.FromSeconds(1);
    internal int ContinuationPumpBatchSize { get; init; } = 100;
    internal TimeSpan ContinuationClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan ExpiredOwnerScanInterval { get; init; } = MaximumScanInterval;
    internal TimeSpan ContinuationDrainTimeout { get; init; } = TimeSpan.FromSeconds(25);
    internal int ContinuationMaxDriveAttemptsBeforePark { get; init; } = DurableContinuationPump.DefaultMaxDriveAttemptsBeforePark;
    internal TimeSpan ContinuationInitialFailureBackoff { get; init; } = DurableContinuationPump.DefaultInitialFailureBackoff;
    internal int MaxCommandsPerSegment { get; init; } = DurableDriverBudget.Default.MaxCommandsPerSegment;
    internal TimeSpan MaxSegmentDuration { get; init; } = DurableDriverBudget.Default.MaxSegmentDuration;
    internal TimeSpan TimerSweepInterval { get; init; } = TimeSpan.FromSeconds(1);
    internal int TimerSweepBatchSize { get; init; } = 100;
    internal TimeSpan TimerClaimLeaseDuration { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan OperationalSweepInterval { get; init; } = TimeSpan.FromMinutes(1);
    internal TimeSpan StuckDetectionThreshold { get; init; } = DurableOperationalDefaults.StuckDetectionThreshold;
    internal TimeSpan TransientFailureBackoff { get; init; } = TimeSpan.FromSeconds(1);

    internal void Validate()
    {
        Duration(OutboxPumpInterval, MaximumTimer, nameof(OutboxPumpInterval));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(OutboxPumpBatchSize);
        Duration(OutboxClaimLeaseDuration, MaximumTimer, nameof(OutboxClaimLeaseDuration));
        Duration(ContinuationPumpInterval, MaximumTimer, nameof(ContinuationPumpInterval));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ContinuationPumpBatchSize);
        Duration(ContinuationClaimLeaseDuration, MaximumTimer, nameof(ContinuationClaimLeaseDuration));
        Duration(ExpiredOwnerScanInterval, MaximumScanInterval, nameof(ExpiredOwnerScanInterval));
        Duration(ContinuationDrainTimeout, MaximumTimer - CleanupAllowance, nameof(ContinuationDrainTimeout));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ContinuationMaxDriveAttemptsBeforePark);
        Duration(ContinuationInitialFailureBackoff, DurableFailureBackoff.Maximum, nameof(ContinuationInitialFailureBackoff));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxCommandsPerSegment);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxCommandsPerSegment, DurableDriverBudget.Default.MaxCommandsPerSegment);
        Duration(MaxSegmentDuration, MaximumTimer, nameof(MaxSegmentDuration));
        Duration(TimerSweepInterval, MaximumTimer, nameof(TimerSweepInterval));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(TimerSweepBatchSize);
        Duration(TimerClaimLeaseDuration, MaximumTimer, nameof(TimerClaimLeaseDuration));
        Duration(OperationalSweepInterval, MaximumTimer, nameof(OperationalSweepInterval));
        Duration(StuckDetectionThreshold, MaximumTimer, nameof(StuckDetectionThreshold));
        Duration(TransientFailureBackoff, MaximumTimer, nameof(TransientFailureBackoff));

        static void Duration(TimeSpan duration, TimeSpan maximum, string name)
        {
            if (duration <= TimeSpan.Zero || duration > maximum || duration.Ticks % TimeSpan.TicksPerMillisecond != 0)
                throw new ArgumentOutOfRangeException(name, duration, $"Expected whole milliseconds from 1 through {maximum.TotalMilliseconds}.");
        }
    }
}
