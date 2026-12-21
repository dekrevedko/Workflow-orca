using OrcaCore.Engine.Durable.Driver;

namespace OrcaCore.Hosting;

/// <summary>Hosted projection. The registered worker owns the single validated policy.</summary>
internal sealed class DurableHostedServiceOptions
{
    private bool frozen;
    private DurableWorkerPolicy policy = new();
    private ContinuationGroupingOptions grouping = ContinuationGroupingOptions.Default;

    internal DurableWorkerPolicy Policy
    {
        get => policy;
        set { EnsureMutable(); policy = value; }
    }

    internal ContinuationGroupingOptions Grouping
    {
        get => grouping;
        set { EnsureMutable(); grouping = value; }
    }

    private void EnsureMutable()
    {
        if (frozen) throw new InvalidOperationException("The registered worker policy is frozen.");
    }

    internal bool Matches(ValidatedDurableEngineHostOptions worker)
    {
        if (Policy != worker.OperatingPolicy || Grouping != worker.Grouping) return false;
        frozen = true;
        return true;
    }

    public void Validate()
    {
        Grouping.Validate();
        try { Policy.Validate(); }
        catch (ArgumentOutOfRangeException error)
        {
            var name = error.ParamName == nameof(StuckDetectionThreshold) ? "stuck-detection threshold" : error.ParamName;
            throw new InvalidOperationException($"Invalid hosted {name}.", error);
        }
    }

    public TimeSpan OutboxPumpInterval
    {
        get => Policy.OutboxPumpInterval;
        set => Policy = Policy with { OutboxPumpInterval = value };
    }

    public int OutboxPumpBatchSize
    {
        get => Policy.OutboxPumpBatchSize;
        set => Policy = Policy with { OutboxPumpBatchSize = value };
    }

    public TimeSpan OutboxClaimLeaseDuration
    {
        get => Policy.OutboxClaimLeaseDuration;
        set => Policy = Policy with { OutboxClaimLeaseDuration = value };
    }

    public TimeSpan ContinuationPumpInterval
    {
        get => Policy.ContinuationPumpInterval;
        set => Policy = Policy with { ContinuationPumpInterval = value };
    }

    public int ContinuationPumpBatchSize
    {
        get => Policy.ContinuationPumpBatchSize;
        set => Policy = Policy with { ContinuationPumpBatchSize = value };
    }

    public TimeSpan ContinuationClaimLeaseDuration
    {
        get => Policy.ContinuationClaimLeaseDuration;
        set => Policy = Policy with { ContinuationClaimLeaseDuration = value };
    }

    public TimeSpan ExpiredOwnerScanInterval
    {
        get => Policy.ExpiredOwnerScanInterval;
        set => Policy = Policy with { ExpiredOwnerScanInterval = value };
    }

    public TimeSpan ContinuationDrainTimeout
    {
        get => Policy.ContinuationDrainTimeout;
        set => Policy = Policy with { ContinuationDrainTimeout = value };
    }

    public int ContinuationMaxDriveAttemptsBeforePark
    {
        get => Policy.ContinuationMaxDriveAttemptsBeforePark;
        set => Policy = Policy with { ContinuationMaxDriveAttemptsBeforePark = value };
    }

    public TimeSpan ContinuationInitialFailureBackoff
    {
        get => Policy.ContinuationInitialFailureBackoff;
        set => Policy = Policy with { ContinuationInitialFailureBackoff = value };
    }

    public int MaxCommandsPerSegment
    {
        get => Policy.MaxCommandsPerSegment;
        set => Policy = Policy with { MaxCommandsPerSegment = value };
    }

    public TimeSpan MaxSegmentDuration
    {
        get => Policy.MaxSegmentDuration;
        set => Policy = Policy with { MaxSegmentDuration = value };
    }

    public TimeSpan TimerSweepInterval
    {
        get => Policy.TimerSweepInterval;
        set => Policy = Policy with { TimerSweepInterval = value };
    }

    public int TimerSweepBatchSize
    {
        get => Policy.TimerSweepBatchSize;
        set => Policy = Policy with { TimerSweepBatchSize = value };
    }

    public TimeSpan TimerClaimLeaseDuration
    {
        get => Policy.TimerClaimLeaseDuration;
        set => Policy = Policy with { TimerClaimLeaseDuration = value };
    }

    public TimeSpan OperationalSweepInterval
    {
        get => Policy.OperationalSweepInterval;
        set => Policy = Policy with { OperationalSweepInterval = value };
    }

    public TimeSpan StuckDetectionThreshold
    {
        get => Policy.StuckDetectionThreshold;
        set => Policy = Policy with { StuckDetectionThreshold = value };
    }

    public TimeSpan TransientFailureBackoff
    {
        get => Policy.TransientFailureBackoff;
        set => Policy = Policy with { TransientFailureBackoff = value };
    }
}
