using OrcaCore.Abstractions.Durable;
using System.Text.Json.Serialization;
using OrcaCore.Abstractions.Ids;
using DurableWorkflowEvent = global::OrcaCore.Abstractions.Durable.WorkflowEvent;
using ProjectionActiveWaitSnapshot = global::OrcaCore.Abstractions.Providers.WorkflowProjectionActiveWaitSnapshot;
using ProjectionWorkflowInstanceSnapshot = global::OrcaCore.Abstractions.Providers.WorkflowProjectionSnapshot;

namespace OrcaCore.Abstractions.Providers;

/// <summary>
/// Carries all writes for one accepted durable mutation.
/// </summary>
public sealed record ProviderCommitBatch
{
    [JsonIgnore] internal DurableSubscription[]? Subscriptions { get; init; }
    [JsonIgnore] internal WorkerActivation? Activation { get; init; }
    [JsonIgnore] internal WorkflowCatalogEntry? WaitContract { get; init; }
    [JsonIgnore] internal bool? OwnerCleanupPending { get; init; }
    [JsonIgnore] internal ExecutionGrant? Owner { get; init; }
    [JsonIgnore] internal DateTimeOffset? OwnerDeadline { get; init; }
    [JsonIgnore] internal string[]? OwnerConfirmedTokens { get; init; }
    [JsonIgnore] internal IReadOnlyDictionary<Guid, long>? OwnerVerifiedSettlements { get; init; }
    [JsonIgnore] internal ProtectedPosition? OwnerProtectedHead { get; init; }
    [JsonIgnore] internal Guid[]? OwnerSettlementIntents { get; init; }
    [JsonIgnore] internal bool OwnerAwaitingRelease { get; init; }
    [JsonIgnore] internal bool OwnerFailureElected { get; init; }
    [JsonIgnore] internal OrdinaryParking? Parking { get; init; }
    [JsonIgnore] internal Guid[]? WaitIds { get; init; }
    [JsonIgnore] internal OrdinaryWait? Parked { get; init; }
    [JsonIgnore] internal OrdinaryAdmission? Ordinary { get; init; }
    [JsonIgnore] internal DispatchDecision? OwnerDecision { get; init; }
    [JsonIgnore] internal IReadOnlyDictionary<string, AttemptPosition>? OwnerCurrentAttempts { get; init; }

    /// <summary>Gets the separate, versioned DAG aggregate append, absent for workflow streams.</summary>
    public global::OrcaCore.Abstractions.Providers.Dag.DagRunAppendV1? DagRun { get; init; }

    /// <summary>
    /// Gets the workflow stream being appended.
    /// </summary>
    public required WorkflowStreamId StreamId { get; init; }

    /// <summary>
    /// Gets the expected stream version for optimistic concurrency.
    /// </summary>
    public required StreamVersion ExpectedVersion { get; init; }

    /// <summary>
    /// Gets the workflow events to append.
    /// </summary>
    public IReadOnlyList<DurableWorkflowEvent> Events { get; init; } = [];

    /// <summary>
    /// Gets the optional checkpoint write.
    /// </summary>
    public CheckpointWrite? Checkpoint { get; init; }

    /// <summary>
    /// Gets inbox state updates included in the commit.
    /// </summary>
    public IReadOnlyList<InboxWrite> InboxOperations { get; init; } = [];

    /// <summary>
    /// Gets inbox-route revisions compared and advanced in the same transaction as this commit.
    /// </summary>
    public IReadOnlyList<InboxRouteMutation> InboxRouteMutations { get; init; } = [];

    /// <summary>Gets direct-target pending records terminalized without deleting ownership.</summary>
    public IReadOnlyList<InboxTargetPoisonWrite> InboxTargetPoisonOperations { get; init; } = [];

    /// <summary>
    /// Gets outbox records derived in the commit.
    /// </summary>
    public IReadOnlyList<OutboxWrite> OutboxRecords { get; init; } = [];

    /// <summary>
    /// Gets projection writes included in the commit boundary.
    /// </summary>
    public IReadOnlyList<ProjectionWrite> ProjectionOperations { get; init; } = [];

    /// <summary>
    /// Gets durable timer schedules included in the same commit boundary as the events that declared them.
    /// </summary>
    public IReadOnlyList<TimerScheduleRequest> TimerSchedules { get; init; } = [];

    /// <summary>
    /// Gets durable start idempotency keys bound in the same commit as the start event.
    /// </summary>
    public IReadOnlyList<StartIdempotencyWrite> StartIdempotencyOperations { get; init; } = [];
}

/// <summary>
/// Records the durable mapping from a caller-supplied start idempotency key to the instance that won it.
/// </summary>
public sealed record StartIdempotencyWrite(
    string IdempotencyKey,
    InstanceId InstanceId,
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion,
    string DefinitionFingerprint,
    string InputFingerprint)
{
    /// <summary>References the declared wire schema separately from the input bytes.</summary>
    public string? InputSchemaDigest { get; init; }

    /// <summary>References the admitted definition manifest independently of the plan.</summary>
    public string? ContractDigest { get; init; }
}

/// <summary>
/// Describes the result of a successful append.
/// </summary>
public sealed record AppendEventsResult(StreamVersion NewVersion)
{
    internal OrdinaryWait? Parked { get; init; }
    internal bool ResourceWake { get; init; }
}

/// <summary>
/// Describes one checkpoint payload write.
/// </summary>
public sealed record CheckpointWrite(
    InstanceId InstanceId,
    StreamVersion StreamVersion,
    string ContentType,
    byte[] Payload)
{
    /// <summary>
    /// Gets the workflow definition identity restored by this checkpoint when known.
    /// </summary>
    public DefinitionId? DefinitionId { get; init; }

    /// <summary>
    /// Gets the parent workflow instance restored by this checkpoint when known.
    /// </summary>
    public InstanceId? ParentInstanceId { get; init; }

    /// <summary>
    /// Gets the root workflow instance restored by this checkpoint when known.
    /// </summary>
    public InstanceId? RootInstanceId { get; init; }

    /// <summary>
    /// Gets the workflow definition version restored by this checkpoint when known.
    /// </summary>
    public DefinitionVersion? DefinitionVersion { get; init; }

    /// <summary>
    /// Gets the lifecycle status restored by this checkpoint when known.
    /// </summary>
    public global::OrcaCore.WorkflowInstanceStatus? Status { get; init; }

    /// <summary>
    /// Gets the last completed step path restored by this checkpoint when known.
    /// </summary>
    public string? LastStepPath { get; init; }

    /// <summary>
    /// Gets the failure summary restored by this checkpoint when known.
    /// </summary>
    public string? ErrorSummary { get; init; }

    /// <summary>
    /// Gets the completion outcome restored by this checkpoint when known.
    /// </summary>
    public string? OutcomeName { get; init; }

    /// <summary>
    /// Gets the continue-as-new generation restored by this checkpoint.
    /// </summary>
    public int ContinueAsNewGeneration { get; init; }

    /// <summary>
    /// Gets engine runtime collections that must survive checkpoint compaction.
    /// </summary>
    public WorkflowRuntimeCheckpointState RuntimeState { get; init; } = WorkflowRuntimeCheckpointState.Empty;
}

/// <summary>
/// Captures non-business durable runtime state materialized into a checkpoint.
/// </summary>
public sealed record WorkflowRuntimeCheckpointState
{
    /// <summary>Gets the original instance creation time, absent in legacy checkpoints.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Gets the occurrence time of the last fact materialized at this checkpoint, absent in legacy checkpoints.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>
    /// Gets an empty runtime-state checkpoint.
    /// </summary>
    public static WorkflowRuntimeCheckpointState Empty { get; } = new();

    /// <summary>
    /// Gets active durable timers.
    /// </summary>
    public IReadOnlyList<CheckpointActiveTimer> ActiveTimers { get; init; } = [];

    /// <summary>
    /// Gets active durable waits.
    /// </summary>
    public IReadOnlyList<CheckpointActiveWait> ActiveWaits { get; init; } = [];

    /// <summary>
    /// Gets active resource-pool tickets.
    /// </summary>
    public IReadOnlyList<ResourcePoolTicket> ActiveResourceTickets { get; init; } = [];

    /// <summary>
    /// Gets matched-wait resume envelopes not yet consumed by a driver advancement commit.
    /// </summary>
    public IReadOnlyList<CheckpointPendingResume> PendingResumes { get; init; } = [];

    /// <summary>
    /// Gets the consecutive continuation failure count for the unresolved committed position.
    /// </summary>
    public int ContinuationFailureCount { get; init; }

    /// <summary>
    /// Gets the checkpoint position whose continuation attempts are failing.
    /// </summary>
    public StreamVersion? ContinuationFailurePositionStreamVersion { get; init; }

    /// <summary>
    /// Gets when another host may retry the failed continuation.
    /// </summary>
    public DateTimeOffset? ContinuationRetryNotBefore { get; init; }
}

/// <summary>
/// Checkpoint materialization of one matched-wait resume envelope awaiting driver consumption.
/// </summary>
public sealed record CheckpointPendingResume(
    WaitId WaitId,
    EventId MatchedEventId,
    string? EventName,
    CorrelationId? CorrelationId,
    string? BranchId,
    string? PayloadContentType,
    byte[]? Payload,
    DateTimeOffset MatchedAt)
{
    /// <summary>Gets the original accepted event occurrence, absent in legacy or kernel matches.</summary>
    public DateTimeOffset? OriginalOccurredAt { get; init; }

    /// <summary>Gets the original accepted event's nullable causation identity.</summary>
    public EventId? OriginalCausationEventId { get; init; }

    /// <summary>Exact concrete subscription member proven at the original match.</summary>
    public DurableSubscriptionMember? SelectedMember { get; init; }

    /// <summary>Gets the matched application-owned event-contract version, when event-backed.</summary>
    public int? EventContractVersion { get; init; }

    public FiberId? FiberId { get; init; }

    public ScopeId? ScopeId { get; init; }

    public long WaitSequence { get; init; }
}

/// <summary>
/// Checkpoint materialization of one active timer.
/// </summary>
public sealed record CheckpointActiveTimer(
    TimerId TimerId,
    DateTimeOffset FireAt,
    string WakeupName,
    DateTimeOffset RegisteredAt)
{
    public FiberId? FiberId { get; init; }

    public ScopeId? ScopeId { get; init; }
}

/// <summary>
/// Checkpoint materialization of one active wait.
/// </summary>
public sealed record CheckpointActiveWait(
    WaitId WaitId,
    string EventName,
    CorrelationId CorrelationId,
    DateTimeOffset RegisteredAt,
    WaitMode Mode,
    string? BranchId,
    TimerId? TimeoutTimerId = null)
{
    [JsonInclude]
    internal DurableSubscription? Subscription { get; init; }

    /// <summary>Gets the positive application-owned event-contract version.</summary>
    public int EventContractVersion { get; init; } = 1;

    public FiberId? FiberId { get; init; }

    public ScopeId? ScopeId { get; init; }

    public long WaitSequence { get; init; }
}

/// <summary>
/// Describes an inbox state write.
/// </summary>
public sealed record InboxWrite(EventId EventId, InboxRecordState State)
{
    [JsonIgnore] internal WaitId? MatchedWaitId { get; init; }
    [JsonIgnore] internal long? MatchedWaitSequence { get; init; }
    [JsonIgnore] internal long Generation { get; init; }
    [JsonIgnore] internal long? ExpectedDeliveryRevision { get; init; }

    /// <summary>
    /// Gets the deterministic normalized envelope fingerprint for an initial inbox write.
    /// State-only transitions preserve the fingerprint already stored for the target/event pair.
    /// </summary>
    public string? EnvelopeFingerprint { get; init; }

    /// <summary>
    /// Gets the complete normalized envelope and route for an initial acceptance write.
    /// State-only transitions preserve the envelope already stored for the global event identity.
    /// </summary>
    public DurableEventEnvelope? Envelope { get; init; }

    /// <summary>Gets the state that must still own the record when this transition commits.</summary>
    public InboxRecordState? ExpectedState { get; init; }

    /// <summary>Gets the instance that atomically claims a route-level record.</summary>
    public InstanceId? TargetInstanceId { get; init; }
}

/// <summary>Compares and advances one serialized inbox route boundary.</summary>
public sealed record InboxRouteMutation(InboxRouteKey Route, long ExpectedRevision);

/// <summary>Marks unmatched direct events observable when their target becomes terminal.</summary>
public sealed record InboxTargetPoisonWrite(InstanceId InstanceId, string Code, string? Detail = null);

/// <summary>
/// Describes a durable inbox record state.
/// </summary>
public enum InboxRecordState
{
    /// <summary>
    /// The delivery was received but not yet applied.
    /// </summary>
    Received,

    /// <summary>
    /// The delivery was applied to workflow state.
    /// </summary>
    Applied,

    /// <summary>
    /// The delivery was a duplicate and was ignored.
    /// </summary>
    DuplicateIgnored,

    /// <summary>
    /// The delivery cannot be processed automatically.
    /// </summary>
    Poisoned,

    /// <summary>
    /// The delivery was discarded during resume from pause.
    /// </summary>
    DiscardedOnResume
}

/// <summary>
/// Describes an outbox write derived from committed events.
/// </summary>
public sealed record OutboxWrite(OutboxRecordId OutboxRecordId, string Kind, byte[] Payload)
{
    [JsonInclude] internal string? Destination { get; init; }
    [JsonInclude] internal int FailureLimit { get; init; } = 5;
    [JsonInclude] internal int FailureCount { get; init; }
    [JsonInclude] internal long Generation { get; init; }
    [JsonInclude] internal bool MayHaveSent { get; init; }
    [JsonInclude] internal int EnteredAttempt { get; init; }
    [JsonInclude] internal DateTimeOffset? FirstFailureAt { get; init; }
    [JsonInclude] internal DateTimeOffset? LastFailureAt { get; init; }
    [JsonInclude] internal DateTimeOffset? RetryNotBefore { get; init; }
    [JsonInclude] internal string? EventIdentity { get; init; }
    [JsonInclude] internal int EventVersion { get; init; }
    [JsonInclude] internal string? ContentDigest { get; init; }
    [JsonInclude] internal int? ReconciledThroughAttempt { get; init; }
    [JsonInclude] internal string? SafetyReference { get; init; }
    [JsonInclude] internal DateTimeOffset? SafetyUntil { get; init; }
    [JsonInclude] internal string? WorkerWriterKey { get; init; }
    [JsonInclude] internal Guid? WorkerInstanceId { get; init; }
    // Transient store coordinates for validating deliveries, never a new persisted target.
    [JsonIgnore] internal Guid? ClaimedStreamId { get; init; }
    [JsonInclude] internal DateTimeOffset? WorkerEnqueuedAt { get; init; }
    public Guid? DagRunOwner { get; init; }
    public Guid? RecipientHostId { get; init; }
    public Guid? DagRunSubscriptionId { get; init; }

    /// <summary>
    /// Gets the positive durable claim-attempt ordinal when returned by an outbox store;
    /// commit writes use zero before the first claim.
    /// </summary>
    public int DispatchAttempt { get; init; }
}

/// <summary>
/// Describes durable outbox dispatch state.
/// </summary>
public enum OutboxRecordState
{
    /// <summary>
    /// The record is ready to be claimed.
    /// </summary>
    Pending,

    /// <summary>
    /// The record was dispatched successfully.
    /// </summary>
    Dispatched,

    /// <summary>
    /// The record is claimed by a dispatcher.
    /// </summary>
    Claimed,

    /// <summary>
    /// The dispatch failed and may be retried.
    /// </summary>
    Retryable,

    /// <summary>
    /// The dispatch failed permanently.
    /// </summary>
    Poisoned
}

/// <summary>Describes one durable outbox record's dispatch state and terminal poison detail.</summary>
public sealed record OutboxDispatchSnapshot(OutboxRecordState State)
{
    /// <summary>Gets the immutable stable failure code when the record is poisoned.</summary>
    public string? PoisonCode { get; init; }

    /// <summary>Gets optional diagnostic detail when the record is poisoned.</summary>
    public string? PoisonDetail { get; init; }
}

/// <summary>
/// Describes a projection write kind.
/// </summary>
public enum ProjectionOperationKind
{
    /// <summary>
    /// Upserts an instance summary projection.
    /// </summary>
    UpsertSummary,

    /// <summary>
    /// Upserts an active wait projection.
    /// </summary>
    UpsertActiveWait,

    /// <summary>
    /// Removes an active wait projection.
    /// </summary>
    RemoveActiveWait,

    /// <summary>
    /// Appends a history projection entry.
    /// </summary>
    AppendHistory
}

/// <summary>
/// Describes one projection update in a provider commit.
/// </summary>
public sealed record ProjectionWrite(InstanceId InstanceId, ProjectionOperationKind Kind)
{
    /// <summary>
    /// Gets the projected instance summary for upsert operations.
    /// </summary>
    public ProjectionWorkflowInstanceSnapshot? InstanceSnapshot { get; init; }

    /// <summary>
    /// Gets the projected active wait for upsert operations.
    /// </summary>
    public ProjectionActiveWaitSnapshot? ActiveWait { get; init; }

    /// <summary>
    /// Gets the wait identity for remove operations.
    /// </summary>
    public WaitId? WaitId { get; init; }

    /// <summary>
    /// Gets a history entry for append-history projection operations.
    /// </summary>
    public ProjectionHistoryWrite? History { get; init; }
}

/// <summary>
/// Describes one durable history projection entry.
/// </summary>
public sealed record ProjectionHistoryWrite(
    Guid HistoryId,
    DateTimeOffset RecordedAt,
    string Kind,
    string PayloadJson);
