using OrcaCore.Engine.Durable.Driver;

namespace OrcaCore.Hosting;

/// <summary>Configures the operating limits of one Durable worker host.</summary>
/// <remarks>
/// Set on <see cref="DurableEngineHostOptions.OperatingPolicy"/> before registration.
/// Each worker retains its validated values until restart. Leases and retry dates already
/// committed to storage retain their original deadlines. Allow for processing time and
/// database latency when setting a lease. A lease does not grant execution authority.
/// </remarks>
public sealed class DurableHostPolicyOptions
{
    internal DurableWorkerPolicy Values { get; private set; } = new();

    /// <summary>Gets the interval between ordinary outbox scans. Defaults to 1 s. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Lifecycle, workflow-event and hosted DAG child and ready loops. Lower for less idle dispatch delay at higher query load.</remarks>
    public TimeSpan OutboxPumpInterval
    {
        get => Values.OutboxPumpInterval;
        init => Values = Values with { OutboxPumpInterval = value };
    }

    /// <summary>Gets the row limit per outbox lane and read. Defaults to 100. Range 1 through Int32.MaxValue.</summary>
    /// <remarks>Per outbox request, independently for each loop. Larger batches may leave later deliveries waiting under lease.</remarks>
    public int OutboxPumpBatchSize
    {
        get => Values.OutboxPumpBatchSize;
        init => Values = Values with { OutboxPumpBatchSize = value };
    }

    /// <summary>Gets the lease for a newly claimed outbox delivery. Defaults to 5 min. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Each new claim on those lanes. Allow for queueing and the slowest dispatch before expiry.</remarks>
    public TimeSpan OutboxClaimLeaseDuration
    {
        get => Values.OutboxClaimLeaseDuration;
        init => Values = Values with { OutboxClaimLeaseDuration = value };
    }

    /// <summary>Gets the interval between ordinary continuation and inbox scans. Defaults to 1 s. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Periodic ordinary discovery, promotion, inbox and backlog sweep. Wakeups and refill can act sooner.</remarks>
    public TimeSpan ContinuationPumpInterval
    {
        get => Values.ContinuationPumpInterval;
        init => Values = Values with { ContinuationPumpInterval = value };
    }

    /// <summary>Gets the row limit per continuation, recovery, promotion or inbox read. Defaults to 100. Range 1 through Int32.MaxValue.</summary>
    /// <remarks>Base caller bound for ordinary discovery, recovery, promotion and inbox individually. Smaller batches can increase reads.</remarks>
    public int ContinuationPumpBatchSize
    {
        get => Values.ContinuationPumpBatchSize;
        init => Values = Values with { ContinuationPumpBatchSize = value };
    }

    /// <summary>Gets the lease for each newly claimed continuation. Defaults to 5 min. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>New ordinary continuation claims including grouped and compatible fallback reads. Short values may cause overlapping attempts.</remarks>
    public TimeSpan ContinuationClaimLeaseDuration
    {
        get => Values.ContinuationClaimLeaseDuration;
        init => Values = Values with { ContinuationClaimLeaseDuration = value };
    }

    /// <summary>Gets the interval between expired-owner recovery scans. Defaults to 5 s. Range 1–5,000 ms.</summary>
    /// <remarks>Independent scan tick. Keep the document 11 upper bound. Faster discovery costs database work and never overrides an owner.</remarks>
    public TimeSpan ExpiredOwnerScanInterval
    {
        get => Values.ExpiredOwnerScanInterval;
        init => Values = Values with { ExpiredOwnerScanInterval = value };
    }

    /// <summary>Gets the time to drain admitted work after the first stop signal. Defaults to 25 s. Range 1–4,294,963,294 ms.</summary>
    /// <remarks>From first stop signal to cancellation of remaining entered work. Leave four more seconds for conditional cleanup and additional host margin.</remarks>
    public TimeSpan ContinuationDrainTimeout
    {
        get => Values.ContinuationDrainTimeout;
        init => Values = Values with { ContinuationDrainTimeout = value };
    }

    /// <summary>Gets the consecutive failures at one position before quarantine. Defaults to 5. Range 1 through Int32.MaxValue.</summary>
    /// <remarks>Consecutive attributable failures at one unresolved position. One quarantines on the first such failure.</remarks>
    public int ContinuationMaxDriveAttemptsBeforePark
    {
        get => Values.ContinuationMaxDriveAttemptsBeforePark;
        init => Values = Values with { ContinuationMaxDriveAttemptsBeforePark = value };
    }

    /// <summary>Gets the initial delay after an attributable drive failure. Defaults to 1 s. Range 1–60,000 ms.</summary>
    /// <remarks>First delay, doubles up to 60 s. Higher values slow repeated attempts and reduce churn.</remarks>
    public TimeSpan ContinuationInitialFailureBackoff
    {
        get => Values.ContinuationInitialFailureBackoff;
        init => Values = Values with { ContinuationInitialFailureBackoff = value };
    }

    /// <summary>Gets the command admission limit per ordinary segment. Defaults to 64. Range 1–64.</summary>
    /// <remarks>Hard command-admission ceiling. Smaller values increase yields and checkpoint work. Independent decision ceiling retained.</remarks>
    public int MaxCommandsPerSegment
    {
        get => Values.MaxCommandsPerSegment;
        init => Values = Values with { MaxCommandsPerSegment = value };
    }

    /// <summary>Gets the elapsed admission limit per ordinary segment. Defaults to 30 s. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Admission deadline between commands or steps. Longer values permit longer normal visits. Running code can overrun. Allow time for mandatory provider checks before the first command.</remarks>
    public TimeSpan MaxSegmentDuration
    {
        get => Values.MaxSegmentDuration;
        init => Values = Values with { MaxSegmentDuration = value };
    }

    /// <summary>Gets the interval between due-timer sweeps. Defaults to 1 s. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Lower to reduce idle detection delay for due timers. No change to due time.</remarks>
    public TimeSpan TimerSweepInterval
    {
        get => Values.TimerSweepInterval;
        init => Values = Values with { TimerSweepInterval = value };
    }

    /// <summary>Gets the row limit per due-timer read. Defaults to 100. Range 1 through Int32.MaxValue.</summary>
    /// <remarks>Per fenced due-timer read. Smaller values can increase lag during bursts.</remarks>
    public int TimerSweepBatchSize
    {
        get => Values.TimerSweepBatchSize;
        init => Values = Values with { TimerSweepBatchSize = value };
    }

    /// <summary>Gets the lease for each claimed timer. Defaults to 5 min. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Per new timer attempt. Include time spent behind other timers in a batch.</remarks>
    public TimeSpan TimerClaimLeaseDuration
    {
        get => Values.TimerClaimLeaseDuration;
        init => Values = Values with { TimerClaimLeaseDuration = value };
    }

    /// <summary>Gets the interval between operational and reservation sweeps. Defaults to 1 min. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Operational observations and scoped reservation recovery sweep. Increasing it can delay maintenance.</remarks>
    public TimeSpan OperationalSweepInterval
    {
        get => Values.OperationalSweepInterval;
        init => Values = Values with { OperationalSweepInterval = value };
    }

    /// <summary>Gets the inactivity threshold used by hosted diagnostics. Defaults to 5 min. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Inactivity for hosted statistics and associated diagnostics. Lower values may flag healthy long-running work. Explicit requests remain independent.</remarks>
    public TimeSpan StuckDetectionThreshold
    {
        get => Values.StuckDetectionThreshold;
        init => Values = Values with { StuckDetectionThreshold = value };
    }

    /// <summary>Gets the delay after a transient failure of a hosted cycle. Defaults to 1 s. Range 1 through 4,294,967,294 whole milliseconds.</summary>
    /// <remarks>Cancellable pause after a failed guarded service cycle, including hosted DAG loops using that boundary. Unrelated to persisted attempt eligibility.</remarks>
    public TimeSpan TransientFailureBackoff
    {
        get => Values.TransientFailureBackoff;
        init => Values = Values with { TransientFailureBackoff = value };
    }
}
