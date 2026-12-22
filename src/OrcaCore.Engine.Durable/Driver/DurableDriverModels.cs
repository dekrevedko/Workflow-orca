using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

/// <summary>
/// Executes one durable advancement segment for a registered definition (DR-001 interpreter
/// side). Implementations own no threads, timers, queues, or distribution; the driver host
/// invokes them and they emit kernel commands through the processor seam only.
/// </summary>
internal interface IDurableDriverExecutor
{
    bool IsWaitOnlyLease(DurableExecutionEnvelopeV2 envelope, DurableOwnedObligationState lease) => false;

    Task<DurableSegmentResult> RunSegmentAsync(
        DurableDriverContext context,
        CancellationToken cancellationToken);
}

/// <summary>
/// Everything one advancement segment needs: rehydrated facts, persisted position, and the
/// kernel seam. Deterministic inputs per DR-015.
/// </summary>
internal sealed record DurableDriverContext(
    InstanceId InstanceId,
    DurableWorkflowAggregate Aggregate,
    DurableExecutionEnvelopeV2? FiberEnvelope,
    DurableCommandProcessor Processor,
    JsonWorkflowPayloadSerializer Serializer,
    TimeProvider TimeProvider,
    DurableDriverBudget Budget,
    DurableDriveFailureCursor? FailureCursor = null)
{
    internal int CommittedCommands { get; private set; }
    internal bool InitialInline { get; init; }
    internal bool SingleCommand { get; init; }
    internal CancellationToken AdmissionToken { get; init; }
    internal WorkerActivation? Activation { get; init; }

    // The provider's grant is the final execution fence. A queue claim or a
    // previously observed worker snapshot alone never authorizes user code.
    internal bool CanEnter(DurableInstanceOwner? owner)
    {
        if (Activation is null) return true; // Unhosted kernel with no catalog.
        return Processor.Definitions?.Capabilities is { } local && local.CanExecute(Activation) &&
            (Processor.Runtime.Authority is null ||
             owner is { Retired: false } && owner.Grant.Store == local.Incarnation &&
             (local.Partition is null || local.Partition == Processor.Runtime.Partition));
    }

    internal bool CanSettle(DurableInstanceOwner? owner) =>
        Activation is not null && Processor.Definitions?.Capabilities is { } local &&
        local.CanSettle(Activation) && owner is { Retired: false } && owner.Grant.Store == local.Incarnation &&
        (local.Partition is null || local.Partition == Processor.Runtime.Partition) &&
        FiberEnvelope?.OwnedObligations.Any(obligation => obligation.Settlement is not null) == true;

    internal Task<DurableCommandResult> ObserveCommitAsync(Task<DurableCommandResult> operation) =>
        FailureCursor is null ? operation : ObserveCommitCoreAsync(operation);

    private async Task<DurableCommandResult> ObserveCommitCoreAsync(Task<DurableCommandResult> operation)
    {
        var result = await operation.ConfigureAwait(false);
        if (result.Outcome == DurableCommandOutcome.Committed)
        {
            CommittedCommands++;
            FailureCursor!.Observe(result.StreamVersion);
        }
        return result;
    }

}

/// <summary>Last positively observed stream boundary of one claimed drive; never shared by hosts.</summary>
internal sealed class DurableDriveFailureCursor
{
    internal StreamVersion? ObservedThrough { get; private set; }

    internal void Observe(StreamVersion version)
    {
        if (ObservedThrough is not { } previous || version.Value > previous.Value)
            ObservedThrough = version;
    }
}

/// <summary>
/// Hard segment budgets (DR-051). Reaching either budget while runnable ends the segment with
/// committed progress and a fresh continuation record; the worker turn is released and the
/// driver later resumes from the persisted position. Budgets are hard limits — unbounded
/// segments are not a supported production configuration.
/// </summary>
internal sealed record DurableDriverBudget(int MaxCommandsPerSegment, TimeSpan MaxSegmentDuration)
{
    /// <summary>
    /// Execution owner budget: 64 commands / 30 seconds per segment keeps a
    /// segment well below claim lease durations (5 minutes) and grain-turn expectations.
    /// </summary>
    public static DurableDriverBudget Default { get; } = new(64, TimeSpan.FromSeconds(30));

    // Preserve stricter limits when a scheduling turn is shared with other instances.
    internal DurableDriverBudget ForSharedTurn() => new(
        Math.Min(MaxCommandsPerSegment, 32),
        TimeSpan.FromTicks(Math.Min(MaxSegmentDuration.Ticks, TimeSpan.TicksPerSecond)));
}

/// <summary>
/// Why the driver was asked to advance an instance. Opportunistic drives skip instances whose
/// definition is not driver-registered; required drives (claimed continuations) park them
/// (DR-016).
/// </summary>
internal enum DurableDriveMode
{
    Opportunistic,
    Required,
    RequiredShared
}

/// <summary>
/// How one advancement segment ended.
/// </summary>
internal enum DurableSegmentOutcome
{
    /// <summary>
    /// The instance reached a terminal lifecycle state.
    /// </summary>
    Terminal,

    /// <summary>
    /// Every cursor is suspended on runtime-owned work; nothing is runnable.
    /// </summary>
    Suspended,

    /// <summary>
    /// A yield committed; the instance is immediately runnable again (DR-031).
    /// </summary>
    Yielded,

    /// <summary>
    /// A policy admission checkpoint committed and its successor continuation owns execution
    /// of the decorated step (for example, an absolute timeout deadline).
    /// </summary>
    PolicyBoundary,

    /// <summary>
    /// A segment budget was reached while the instance is still runnable (DR-051).
    /// </summary>
    BudgetExhausted,

    /// <summary>
    /// A fresh generation and runnable position committed; its successor continuation owns
    /// further execution.
    /// </summary>
    ContinuedAsNew,

    /// <summary>
    /// A kernel command was rejected because the stream moved; reload and retry (DR-030).
    /// </summary>
    Conflict,

    /// <summary>
    /// The instance was parked with a diagnostic (DR-017).
    /// </summary>
    Parked,

    /// <summary>
    /// The root sequence is exhausted without an End node; the instance stays as committed
    /// (ephemeral parity), and no further advancement is possible.
    /// </summary>
    Idle
}

internal sealed record DurableSegmentResult(
    DurableSegmentOutcome Outcome,
    string? Message = null,
    bool CommittedProgress = false)
{
    // A scheduling hint only. The next segment must reload and validate the exact
    // admission witness, lease and workflow state before entering user code.
    internal bool ImmediateDispatchPending { get; init; }
    internal bool RetryReady { get; init; }

    internal OrcaCoreException? StartRejection { get; init; }

    internal static DurableSegmentResult Terminal { get; } = new(DurableSegmentOutcome.Terminal);

    internal static DurableSegmentResult Suspended { get; } = new(DurableSegmentOutcome.Suspended);

    internal static DurableSegmentResult Yielded { get; } = new(DurableSegmentOutcome.Yielded);

    internal static DurableSegmentResult PolicyBoundary { get; } =
        new(DurableSegmentOutcome.PolicyBoundary, CommittedProgress: true);

    internal static DurableSegmentResult ContinuedAsNew { get; } =
        new(DurableSegmentOutcome.ContinuedAsNew, CommittedProgress: true);

    internal static DurableSegmentResult Idle { get; } = new(DurableSegmentOutcome.Idle);
}
