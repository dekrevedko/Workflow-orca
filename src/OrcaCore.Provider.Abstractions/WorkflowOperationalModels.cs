using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Abstractions.Providers;

/// <summary>Provides one grouped durable workflow count for host and operator diagnostics.</summary>
public sealed record WorkflowOperatorStatisticsGroup(
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion,
    global::OrcaCore.WorkflowInstanceStatus Status,
    long Count);

/// <summary>Provides one grouped stuck-instance count for host and operator diagnostics.</summary>
public sealed record WorkflowOperatorStuckGroup(
    DefinitionId DefinitionId,
    long Count);

/// <summary>Provides one grouped active-wait count for host and operator diagnostics.</summary>
public sealed record WorkflowOperatorActiveWaitGroup(
    DefinitionId DefinitionId,
    global::OrcaCore.EventName EventName,
    long Count);

/// <summary>Provides provider-authoritative durable storage and dispatch pressure.</summary>
public sealed record WorkflowOperationalPressure
{
    public long InternalDagPendingCount { get; init; }
    public long InternalDagRetryableCount { get; init; }
    public long InternalDagClaimedCount { get; init; }
    public long InternalDagPoisonedCount { get; init; }
    public long DagObserverPendingCount { get; init; }
    public long DagObserverRetryableCount { get; init; }
    public long DagObserverClaimedCount { get; init; }
    public long DagObserverPoisonedCount { get; init; }
    public long ActiveDagObserverCount { get; init; }
    public long ExpiredDagObserverCount { get; init; }
    public long ActiveDagRunCount { get; init; }
    public long StuckDagRunCount { get; init; }
    public long DagRunStreamEventCount { get; init; }
    public long DagRunCheckpointCount { get; init; }
    public long DagRunCheckpointLag { get; init; }

    public long ActiveInstanceCount { get; init; }

    public long StuckInstanceCount { get; init; }

    public long ActiveWaitCount { get; init; }

    public long StreamEventCount { get; init; }

    public long CheckpointCount { get; init; }

    public long CheckpointLag { get; init; }

    public long ContinuationPendingCount { get; init; }

    public long ContinuationRetryableCount { get; init; }

    public long ContinuationClaimedCount { get; init; }

    public long ContinuationPoisonedCount { get; init; }

    public long ExternalOutboxPendingCount { get; init; }

    public long ExternalOutboxRetryableCount { get; init; }

    public long ExternalOutboxClaimedCount { get; init; }

    public long ExternalOutboxPoisonedCount { get; init; }
}

/// <summary>
/// Provides one immutable provider-authoritative snapshot used by both host/operator inspection
/// and BCL observable gauges.
/// </summary>
public sealed record WorkflowOperatorStatistics
{
    public required string ProviderName { get; init; }

    public required IReadOnlyList<WorkflowOperatorStatisticsGroup> Groups { get; init; }

    public required IReadOnlyList<WorkflowOperatorStuckGroup> StuckGroups { get; init; }

    public required IReadOnlyList<WorkflowOperatorActiveWaitGroup> ActiveWaitGroups { get; init; }

    public required WorkflowOperationalPressure Pressure { get; init; }
}

/// <summary>
/// Defines the provider-authoritative observation time and validated inactivity threshold for one
/// operational snapshot.
/// </summary>
public sealed record WorkflowOperatorStatisticsRequest
{
    /// <summary>Initializes one deterministic operational-snapshot request.</summary>
    public WorkflowOperatorStatisticsRequest(DateTimeOffset observedAt, TimeSpan stuckThreshold)
    {
        if (stuckThreshold <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(stuckThreshold),
                stuckThreshold,
                "The stuck-detection threshold must be positive.");
        }

        try
        {
            _ = observedAt.Subtract(stuckThreshold);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw new ArgumentOutOfRangeException(
                nameof(stuckThreshold),
                stuckThreshold,
                "The stuck-detection threshold must produce a representable cutoff.");
        }

        ObservedAt = observedAt;
        StuckThreshold = stuckThreshold;
    }

    /// <summary>Gets the runtime-owned observation time.</summary>
    public DateTimeOffset ObservedAt { get; }

    /// <summary>Gets the positive host/operator inactivity threshold.</summary>
    public TimeSpan StuckThreshold { get; }
}

/// <summary>Exposes provider-authoritative operational projections without application enumeration.</summary>
public interface IWorkflowOperationalStore
{
    /// <summary>Persists stuck-instance observations for the supplied provider-authoritative cutoff.</summary>
    Task RefreshStuckStateAsync(
        WorkflowOperatorStatisticsRequest request,
        CancellationToken cancellationToken);

    /// <summary>Captures one immutable grouped statistics and pressure snapshot.</summary>
    Task<WorkflowOperatorStatistics> GetOperatorStatisticsAsync(
        CancellationToken cancellationToken);
}

// Persisted detection flags belong to the operator view. A host observing a shared
// store must count inactivity against its own cutoff within one consistent read.
internal interface IHostedOperatorStatistics
{
    Task<WorkflowOperatorStatistics> ObserveAsync(
        WorkflowOperatorStatisticsRequest request, CancellationToken cancellationToken);

    internal static bool IsInactive(WorkflowProjectionSnapshot snapshot, DateTimeOffset cutoff) =>
        snapshot.Status is (global::OrcaCore.WorkflowInstanceStatus.Pending or
            global::OrcaCore.WorkflowInstanceStatus.Running or
            global::OrcaCore.WorkflowInstanceStatus.CancellationRequested) &&
        (snapshot.LastActiveAt ?? snapshot.UpdatedAt) <= cutoff;
}
