using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.Abstractions.Serialization;
using DurableWorkflowEvent = global::OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Providers.SqlServer.Internal;

/// <summary>
/// Applies the certified workflow-port transitions to one transactionally loaded SQL Server state document.
/// </summary>
internal sealed partial class SqlServerWorkflowStateEngine :
    IWorkflowInboxStore,
    ISubscriptionInbox,
    IWorkflowStartIdempotencyStore,
    IWorkflowOutboxStore,
    IWorkflowProjectionStore,
    IWorkflowOperationalStore,
    IWorkflowProviderMaintenanceStore,
    IMessageDispatcher
{
    internal bool ContainsWorkflow(Guid id) => streams.Any(stream => stream.Key.InstanceId.Value == id && stream.Value.Count != 0);

    internal bool AddDagOutbox(DagRunStoredState run) => DagRunStoreRules.ApplyDagOutbox(run, outbox);

    internal bool PruneDagObserver(Guid runId, Guid subscriptionId, Guid recipientId, DateTimeOffset now)
    {
        var records = outbox.Values.Where(row => row.Write.DagRunOwner == runId && row.Write.DagRunSubscriptionId == subscriptionId &&
            row.Write.RecipientHostId == recipientId && row.Write.Kind == "dag-run-ready-v1").ToArray();
        if (records.Any(row => row.State == OutboxRecordState.Poisoned ||
            row.State == OutboxRecordState.Claimed && row.ClaimedUntil > now)) return false;
        foreach (var row in records) outbox.Remove(row.Write.OutboxRecordId);
        return true;
    }

    private readonly Lock gate = new();
    private readonly Dictionary<EventId, InboxRecord> inbox = [];
    private readonly Dictionary<(EventId EventId, InstanceId InstanceId), InboxRecord> definitionFanoutTargets = [];
    private readonly Dictionary<InboxRouteKey, long> inboxRouteRevisions = [];
    private readonly SubscriptionIndex subscriptions = new();
    private long nextInboxAcceptanceSequence;
    private readonly Dictionary<string, StartedWorkflowIdempotencyRecord> startIdempotency = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InboxStartIntentRecord> startIntents = new(StringComparer.Ordinal);
    private readonly Dictionary<OutboxRecordId, StoredOutboxRecord> outbox = [];
    private readonly List<OutboxWrite> dispatched = [];
    private readonly List<ProjectionWrite> projections = [];
    private readonly List<ProjectionHistoryWrite> history = [];
    private readonly Dictionary<InstanceId, WorkflowProjectionSnapshot> summaries = [];
    private readonly Dictionary<InstanceId, CheckpointWrite> checkpoints = [];
    private readonly Dictionary<WorkflowStreamId, List<DurableWorkflowEvent>> streams = [];
    private readonly Dictionary<TimerId, StoredTimerSchedule> timers = [];
    private readonly TimeProvider timeProvider;
    internal DateTimeOffset? ClaimTime { private get; set; }
    private DateTimeOffset GetClaimTime() => ClaimTime ??
        throw new InvalidOperationException("Claim operations require a serialized provider timestamp.");

    /// <summary>
    /// Initializes an empty SQL Server workflow transition state.
    /// </summary>
    public SqlServerWorkflowStateEngine(TimeProvider? timeProvider = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal SqlServerWorkflowStateEngine(IReadOnlyList<StoredOutboxRecord> queue, TimeProvider? timeProvider)
        : this(timeProvider)
    {
        foreach (var record in queue) outbox.Add(record.Write.OutboxRecordId, record);
    }

    internal SqlServerWorkflowStateEngine(StateSnapshot snapshot, TimeProvider? timeProvider = null)
        : this((snapshot ?? throw new ArgumentNullException(nameof(snapshot))).Outbox, timeProvider)
    {
        recovery = snapshot.Recovery;
        foreach (var entry in snapshot.Subscriptions) subscriptions.Add(entry);
        foreach (var record in snapshot.Inbox)
        {
            inbox.Add(record.EventId, record);
        }

        foreach (var record in snapshot.DefinitionFanoutTargets)
        {
            var instanceId = record.InstanceId ?? throw new InvalidOperationException(
                "A persisted fanout target requires an instance identity.");
            definitionFanoutTargets.Add((record.EventId, instanceId), record);
        }

        foreach (var route in snapshot.InboxRouteRevisions)
        {
            inboxRouteRevisions.Add(route.Route, route.Revision);
        }

        nextInboxAcceptanceSequence = snapshot.NextInboxAcceptanceSequence;
        foreach (var record in snapshot.StartIdempotency)
        {
            startIdempotency.Add(record.IdempotencyKey, record);
        }

        foreach (var record in snapshot.StartIntents)
        {
            startIntents.Add(record.StartIdempotencyKey, record);
        }

        dispatched.AddRange(snapshot.Dispatched);
        projections.AddRange(snapshot.Projections);
        history.AddRange(snapshot.History);
        foreach (var summary in snapshot.Summaries)
        {
            summaries.Add(summary.InstanceId, summary);
        }

        foreach (var checkpoint in snapshot.Checkpoints)
        {
            checkpoints.Add(checkpoint.InstanceId, checkpoint);
        }

        foreach (var stream in snapshot.Streams)
        {
            streams.Add(
                new WorkflowStreamId(stream.InstanceId),
                stream.Events.Select(workflowEvent => workflowEvent.Restore()).ToList());
        }

        foreach (var timer in snapshot.Timers)
        {
            timers.Add(timer.Request.TimerId, timer);
        }
    }

    internal StateSnapshot Capture()
    {
        lock (gate)
        {
            return new StateSnapshot(
                inbox.Values.Select(CloneInboxRecord).ToArray(),
                definitionFanoutTargets.Values.Select(CloneInboxRecord).ToArray(),
                inboxRouteRevisions
                    .Select(pair => new RouteRevisionState(pair.Key, pair.Value))
                    .ToArray(),
                nextInboxAcceptanceSequence,
                startIdempotency.Values.ToArray(),
                startIntents.Values.Select(CloneStartIntent).ToArray(),
                outbox.Values
                    .Select(record => record with { Write = CloneOutboxWrite(record.Write) })
                    .ToArray(),
                dispatched.Select(CloneOutboxWrite).ToArray(),
                projections.ToArray(),
                history.ToArray(),
                summaries.Values.Select(CloneSnapshot).ToArray(),
                checkpoints.Values.Select(CloneCheckpointWrite).ToArray(),
                streams
                    .Select(pair => new WorkflowStreamState(
                        pair.Key.InstanceId,
                        pair.Value.Select(PersistedWorkflowEvent.Capture).ToArray()))
                    .ToArray(),
                timers.Values.Select(timer => timer with { }).ToArray()) { Subscriptions = subscriptions.Capture(), Recovery = recovery };
        }
    }

    internal sealed record StateSnapshot(
        IReadOnlyList<InboxRecord> Inbox,
        IReadOnlyList<InboxRecord> DefinitionFanoutTargets,
        IReadOnlyList<RouteRevisionState> InboxRouteRevisions,
        long NextInboxAcceptanceSequence,
        IReadOnlyList<StartedWorkflowIdempotencyRecord> StartIdempotency,
        IReadOnlyList<InboxStartIntentRecord> StartIntents,
        IReadOnlyList<StoredOutboxRecord> Outbox,
        IReadOnlyList<OutboxWrite> Dispatched,
        IReadOnlyList<ProjectionWrite> Projections,
        IReadOnlyList<ProjectionHistoryWrite> History,
        IReadOnlyList<WorkflowProjectionSnapshot> Summaries,
        IReadOnlyList<CheckpointWrite> Checkpoints,
        IReadOnlyList<WorkflowStreamState> Streams,
        IReadOnlyList<StoredTimerSchedule> Timers)
    {
        // SQL verifies the recovery object on each save. Emit it before potentially large histories.
        [System.Text.Json.Serialization.JsonPropertyOrder(-1)]
        public RecoveryLedger Recovery { get; init; } = new();
        public SubscriptionRegistration[] Subscriptions { get; init; } = [];
    }

    internal sealed record RouteRevisionState(InboxRouteKey Route, long Revision);

    internal sealed record WorkflowStreamState(
        InstanceId InstanceId,
        IReadOnlyList<PersistedWorkflowEvent> Events);

    internal sealed record PersistedWorkflowEvent(string EventType, string Payload)
    {
        internal static PersistedWorkflowEvent Capture(DurableWorkflowEvent workflowEvent) =>
            new(WorkflowEventCodec.ToEventType(workflowEvent), WorkflowEventCodec.Serialize(workflowEvent));

        internal DurableWorkflowEvent Restore() => WorkflowEventCodec.Deserialize(EventType, Payload);
    }

    /// <inheritdoc />
    public Task<Option<CheckpointWrite>> LoadCheckpointAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult(checkpoints.TryGetValue(instanceId, out var checkpoint)
                ? Option<CheckpointWrite>.Some(CloneCheckpointWrite(checkpoint))
                : Option<CheckpointWrite>.None);
        }
    }

    /// <inheritdoc />
    public Task<Result<AppendEventsResult>> AppendAsync(
        ProviderCommitBatch batch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        _ = batch.StreamId.InstanceId;
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (batch.OutboxRecords.Any(write => outbox.TryGetValue(write.OutboxRecordId, out var row) &&
                    row.ObserverVersion.HasValue))
                return Task.FromResult(DagRunStoreRules.Failure("DAG_INTEGRITY_CONFLICT", "outbox identity collision"));
            var conflictingEventId = batch.InboxOperations
                .Where(operation => operation.EnvelopeFingerprint is not null)
                .Where(operation => inbox.TryGetValue(operation.EventId, out var existing) &&
                    (existing.InstanceId is null || !existing.InstanceId.Equals(batch.StreamId.InstanceId) ||
                     !string.Equals(
                         existing.EnvelopeFingerprint,
                         operation.EnvelopeFingerprint,
                         StringComparison.Ordinal)))
                .Select(operation => operation.EventId)
                .FirstOrDefault();
            if (conflictingEventId is not null)
            {
                return Task.FromResult(EventStoreConflict.EventIdAlreadyExists(conflictingEventId));
            }


            var changedRoute = batch.InboxRouteMutations.FirstOrDefault(mutation =>
                CurrentRouteRevision(mutation.Route) != mutation.ExpectedRevision);
            if (changedRoute is not null)
            {
                return Task.FromResult(EventStoreConflict.InboxRouteChanged(changedRoute.Route));
            }

            var invalidInboxTransition = batch.InboxOperations.FirstOrDefault(operation =>
            {
                if (!TryGetInboxOperationRecord(operation, out var existing))
                    return operation.ExpectedState.HasValue || string.IsNullOrWhiteSpace(operation.EnvelopeFingerprint);
                return !RecoveryRules.CanApply(existing, operation) ||
                    !WorkflowWriteSet.OwnsInboxRecord(batch.StreamId.InstanceId, operation, existing) ||
                    operation.ExpectedState is { } expected && existing.State != expected;
            });
            if (invalidInboxTransition is not null)
            {
                var route = batch.InboxRouteMutations.FirstOrDefault()?.Route ??
                    InboxRouteKey.Direct(
                        batch.StreamId.InstanceId,
                        EventName.Create("inbox-transition"),
                        EventContractVersion.Initial,
                        CorrelationId.Create("inbox-transition"));
                return Task.FromResult(EventStoreConflict.InboxRouteChanged(route));
            }

            var actualVersion = new StreamVersion(streams.TryGetValue(batch.StreamId, out var existingStream) ? existingStream.Count : 0);
            if (actualVersion != batch.ExpectedVersion)
            {
                return Task.FromResult(EventStoreConflict.ExpectedVersionMismatch(
                    batch.ExpectedVersion,
                    actualVersion));
            }

            var conflictingStartKey = FindConflictingStartIdempotencyKey(batch.StartIdempotencyOperations);
            if (conflictingStartKey is not null)
            {
                return Task.FromResult(EventStoreConflict.StartIdempotencyKeyAlreadyExists(conflictingStartKey));
            }

            var incompatiblePendingStart = FindIncompatiblePendingStart(batch.StartIdempotencyOperations);
            if (incompatiblePendingStart is not null)
            {
                return Task.FromResult(EventStoreConflict.StartIdempotencyKeyAlreadyExists(incompatiblePendingStart));
            }
            if (!StoredTimerSchedule.CanSchedule(timers, batch))
                return Task.FromResult(InstanceAuthority.Conflict());

            if (batch.OutboxRecords.Count > 0)
            {
                var newIds = new HashSet<OutboxRecordId>();
                foreach (var write in batch.OutboxRecords)
                {
                    if (outbox.ContainsKey(write.OutboxRecordId) || !newIds.Add(write.OutboxRecordId))
                    {
                        return Task.FromResult(Result<AppendEventsResult>.Failure(
                            new WorkflowConcurrencyException($"Outbox record '{write.OutboxRecordId}' already exists.")));
                    }
                }
            }

            var stream = existingStream ?? GetStream(batch.StreamId);
            stream.AddRange(batch.Events);
            ApplyInboxOperations(batch.StreamId.InstanceId, batch.InboxOperations);
            AdvanceInboxRoutes(batch.InboxRouteMutations);
            ApplyStartIdempotencyOperations(batch.StartIdempotencyOperations);
            MaterializePendingStarts(batch.StartIdempotencyOperations);
            var workerTurn = batch.OutboxRecords.Count == 0 || outbox.Count == 0
                ? 0L : outbox.Values.Max(r => r.WorkerTurn);
            foreach (var record in batch.OutboxRecords)
            {
                outbox[record.OutboxRecordId] = new StoredOutboxRecord(
                    batch.StreamId.InstanceId,
                    CloneOutboxWrite(record) with { DispatchAttempt = 0 },
                    OutboxRecordState.Pending, WorkerTurn: checked(++workerTurn));
            }

            ApplyProjectionOperations(batch.ProjectionOperations);
            Recovery.Commit(batch, GetClaimTime());
            foreach (var timer in batch.TimerSchedules)
            {
                timers[timer.TimerId] = new StoredTimerSchedule(timer, ClaimedUntil: null);
            }

            if (batch.Checkpoint is { } checkpoint)
            {
                checkpoints[checkpoint.InstanceId] = CloneCheckpointWrite(checkpoint);
            }

            return Task.FromResult(Result<AppendEventsResult>.Success(
                new AppendEventsResult(new StreamVersion(stream.Count))));
        }
    }

    /// <inheritdoc />
    public Task<InboxAcceptanceCommitResult> AcceptAsync(
        InboxAcceptance acceptance,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(acceptance);
        cancellationToken.ThrowIfCancellationRequested();
        if (acceptance.Envelope.Route.Kind == InboxRouteKinds.Subscriptions)
            return AcceptSubscriptionsAsync(acceptance, 1024, cancellationToken);

        lock (gate)
        {
            if (inbox.TryGetValue(acceptance.Envelope.EventId, out var existing))
            {
                var disposition = string.Equals(
                    existing.EnvelopeFingerprint,
                    acceptance.EnvelopeFingerprint,
                    StringComparison.Ordinal)
                    ? InboxAcceptanceCommitDisposition.Duplicate
                    : InboxAcceptanceCommitDisposition.Conflict;
                return Task.FromResult(new InboxAcceptanceCommitResult(disposition, CloneInboxRecord(existing)));
            }

            var route = CreateInboxRoute(acceptance.Envelope);
            if (route.Kind == InboxRouteKinds.Direct)
            {
                var instanceId = route.InstanceId ?? throw new InvalidOperationException(
                    "A direct inbox route requires an instance.");
                if (!summaries.TryGetValue(instanceId, out var target))
                {
                    return Task.FromResult(new InboxAcceptanceCommitResult(
                        InboxAcceptanceCommitDisposition.DirectInstanceNotFound,
                        null));
                }

                if (IsTerminal(target.Status))
                {
                    return Task.FromResult(new InboxAcceptanceCommitResult(
                        InboxAcceptanceCommitDisposition.DirectInstanceTerminal,
                        null));
                }
            }

            var record = new InboxRecord(
                acceptance.Envelope.Route.Kind == InboxRouteKinds.Direct
                    ? acceptance.Envelope.Route.InstanceId
                    : null,
                acceptance.Envelope.EventId,
                acceptance.EnvelopeFingerprint,
                InboxRecordState.Received)
            {
                Envelope = CloneEnvelope(acceptance.Envelope),
                Route = route,
                AcceptanceSequence = ++nextInboxAcceptanceSequence,
                AcceptedAt = acceptance.AcceptedAt
            };
            inbox.Add(record.EventId, record);
            inboxRouteRevisions[route] = CurrentRouteRevision(route) + 1;
            return Task.FromResult(new InboxAcceptanceCommitResult(
                InboxAcceptanceCommitDisposition.Accepted,
                CloneInboxRecord(record)));
        }
    }

    /// <inheritdoc />
    public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(
        InboxDefinitionFanoutAcceptance request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.MaximumTargetCount);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Acceptance.Envelope.Route.Kind != InboxRouteKinds.DefinitionFanout ||
            !Equals(request.Acceptance.Envelope.Route.DefinitionId, request.DefinitionId))
        {
            throw new ArgumentException(
                "Definition fanout requires a matching definition-fanout envelope route.",
                nameof(request));
        }

        lock (gate)
        {
            var targets = summaries.Values.Where(s => s.DefinitionId.Equals(request.DefinitionId) && !IsTerminal(s.Status));
            return Task.FromResult(subscriptions.Accept(request.Acceptance, request.MaximumTargetCount, inbox,
                definitionFanoutTargets, inboxRouteRevisions, ref nextInboxAcceptanceSequence, targets, checkpoints.ContainsKey));
        }
    }

    public Task<InboxAcceptanceCommitResult> AcceptSubscriptionsAsync(
        InboxAcceptance acceptance, int maximumTargetCount, CancellationToken token)
    {
        if (acceptance.Envelope.Route.Kind != InboxRouteKinds.Subscriptions)
            throw new ArgumentException("Expected a subscription route.", nameof(acceptance));
        ArgumentOutOfRangeException.ThrowIfNegative(maximumTargetCount);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(subscriptions.Accept(acceptance, maximumTargetCount, inbox,
                definitionFanoutTargets, inboxRouteRevisions, ref nextInboxAcceptanceSequence, null, checkpoints.ContainsKey));
        }
    }

    /// <inheritdoc />
    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(
        InboxStartOrDeliverAcceptance request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StartIdempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkflowInputContentType);
        ArgumentNullException.ThrowIfNull(request.WorkflowInputPayload);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.WorkflowInputFingerprint);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateStartOrDeliverRoute(request);

        lock (gate)
        {
            var acceptance = request.Acceptance;
            if (inbox.TryGetValue(acceptance.Envelope.EventId, out var existingEvent))
            {
                return Task.FromResult(ClassifyInboxAcceptance(existingEvent, acceptance.EnvelopeFingerprint));
            }

            if (TryCreateStartConflict(request, out var conflict))
            {
                return Task.FromResult(new InboxAcceptanceCommitResult(
                    InboxAcceptanceCommitDisposition.StartConflict,
                    null)
                {
                    StartConflict = conflict
                });
            }

            startIdempotency.TryGetValue(request.StartIdempotencyKey, out var started);
            if (!startIntents.TryGetValue(request.StartIdempotencyKey, out var intent))
            {
                intent = new InboxStartIntentRecord(
                    request.StartIdempotencyKey,
                    request.DefinitionId,
                    request.DefinitionVersion,
                    request.WorkflowInputContentType,
                    [.. request.WorkflowInputPayload],
                    request.WorkflowInputFingerprint,
                    started is null ? InboxStartIntentState.Pending : InboxStartIntentState.Materialized)
                {
                    WorkflowInputSchemaDigest = request.Acceptance.Envelope.Route.WorkflowInputSchemaDigest,
                    InstanceId = started?.InstanceId,
                    DefinitionFingerprint = started?.DefinitionFingerprint
                };
                startIntents.Add(intent.StartIdempotencyKey, intent);
            }

            var route = started is null
                ? null
                : InboxRouteKey.Direct(
                    started.InstanceId,
                    EventName.Create(acceptance.Envelope.EventName),
                    new EventContractVersion(acceptance.Envelope.EventContractVersion),
                    acceptance.Envelope.CorrelationId);
            var record = new InboxRecord(
                started?.InstanceId,
                acceptance.Envelope.EventId,
                acceptance.EnvelopeFingerprint,
                InboxRecordState.Received)
            {
                Envelope = CloneEnvelope(acceptance.Envelope),
                Route = route,
                AcceptanceSequence = ++nextInboxAcceptanceSequence,
                AcceptedAt = acceptance.AcceptedAt
            };
            inbox.Add(record.EventId, record);
            if (route is not null)
            {
                inboxRouteRevisions[route] = CurrentRouteRevision(route) + 1;
            }

            return Task.FromResult(new InboxAcceptanceCommitResult(
                InboxAcceptanceCommitDisposition.Accepted,
                CloneInboxRecord(record)));
        }
    }

    /// <inheritdoc />
    public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(
        string startIdempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(startIdempotencyKey);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            return Task.FromResult(startIntents.TryGetValue(startIdempotencyKey, out var intent)
                ? Option<InboxStartIntentRecord>.Some(CloneStartIntent(intent))
                : Option<InboxStartIntentRecord>.None);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DurableWorkflowEvent>> LoadTailAsync(
        WorkflowStreamId streamId,
        StreamVersion afterVersion,
        CancellationToken cancellationToken)
    {
        _ = streamId.InstanceId;
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            var events = streams.TryGetValue(streamId, out var stream)
                ? stream.Skip((int)afterVersion.Value).ToArray()
                : [];
            return Task.FromResult<IReadOnlyList<DurableWorkflowEvent>>(events);
        }
    }

    /// <inheritdoc />
    public Task<Option<InboxRecord>> GetAsync(
        InstanceId instanceId,
        EventId eventId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        ArgumentNullException.ThrowIfNull(eventId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (definitionFanoutTargets.TryGetValue((eventId, instanceId), out var target))
            {
                return Task.FromResult(Option<InboxRecord>.Some(CloneInboxRecord(target)));
            }

            return Task.FromResult(inbox.TryGetValue(eventId, out var record) && record.InstanceId?.Equals(instanceId) == true
                ? Option<InboxRecord>.Some(CloneInboxRecord(record))
                : Option<InboxRecord>.None);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(
        EventId eventId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<InboxRecord>>(
                definitionFanoutTargets.Values
                    .Where(record => record.EventId.Equals(eventId))
                    .OrderBy(record => record.InstanceId!.Value)
                    .Select(CloneInboxRecord)
                    .ToArray());
        }
    }

    /// <inheritdoc />
    public Task<Option<InboxRecord>> GetByEventIdAsync(
        EventId eventId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult(inbox.TryGetValue(eventId, out var record)
                ? Option<InboxRecord>.Some(CloneInboxRecord(record))
                : Option<InboxRecord>.None);
        }
    }

    /// <inheritdoc />
    public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(
        InboxMatchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            var routes = request.Routes.ToHashSet();
            var pending = DeliveryRecords()
                .Where(record => record.State == InboxRecordState.Received &&
                    (record.InstanceId is null || request.InstanceId.Equals(record.InstanceId)) &&
                    record.Route is not null && routes.Contains(record.Route))
                .OrderBy(record => record.AcceptanceSequence)
                .ThenBy(record => record.EventId.Value, StringComparer.Ordinal)
                .FirstOrDefault();
            return Task.FromResult(new InboxMatchSnapshot(
                pending is null ? null : CloneInboxRecord(pending),
                request.Routes.Select(route => new InboxRouteRevision(route, CurrentRouteRevision(route))).ToArray()));
        }
    }

    // Transaction-local selection metadata. Never persist a worker decision.
    internal Dictionary<Guid, (string Definition, bool Eligible)> Targets { get; } = [];
    internal List<Guid> MissingActivations { get; } = [];

    internal IEnumerable<Guid> PendingActivations() => outbox.Values
        .Where(row => row.State is OutboxRecordState.Pending or OutboxRecordState.Retryable or OutboxRecordState.Claimed &&
                      row.Write.Kind == OutboxKinds.Continue)
        .Select(row => row.InstanceId.Value)
        .Concat(definitionFanoutTargets.Values.Where(row => row.State == InboxRecordState.Received &&
            row.Route?.Kind == InboxRouteKinds.SubscriptionTarget).Select(row => row.InstanceId!.Value)).Distinct();

    /// <inheritdoc />
    public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(
        long afterAcceptanceSequence,
        int maxCount,
        CancellationToken cancellationToken) =>
        ListEligibleAsync(null, afterAcceptanceSequence, maxCount, null, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(
        DateTimeOffset eligibleAt,
        int maxCount,
        CancellationToken cancellationToken) =>
        ListEligibleAsync(null, 0, maxCount, eligibleAt, cancellationToken);

    internal Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities? capabilities,
        long after, int limit, DateTimeOffset? retryAt, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        token.ThrowIfCancellationRequested();

        lock (gate)
        {
            var eligible = DeliveryRecords().Where(record =>
                record.State == InboxRecordState.Received &&
                (capabilities is null || PendingStartKey(record) is not { } key || capabilities.Definitions.Contains(key)));
            var ordered = retryAt is { } at
                ? eligible.Where(record => record.HandoffFailureCount > 0 && record.HandoffRetryNotBefore <= at)
                    .OrderBy(record => record.HandoffRetryNotBefore).ThenBy(record => record.AcceptanceSequence)
                : eligible.Where(record => record.AcceptanceSequence > after).OrderBy(record => record.AcceptanceSequence);
            return Task.FromResult<IReadOnlyList<InboxRecord>>(ordered
                .ThenBy(record => record.EventId.Value, StringComparer.Ordinal)
                .Take(limit).Select(CloneInboxRecord).ToArray());
        }
    }

    private static string? PendingStartKey(InboxRecord record) =>
        record.InstanceId is null && record.Envelope?.Route is { Kind: InboxRouteKinds.StartOrDeliver,
            DefinitionId: { } id, DefinitionVersion: { } version }
            ? WorkerCapabilities.DefinitionKey(id.Value, version.Value)
            : null;

    internal IReadOnlyList<WorkerBacklog> Backlog(WorkerCapabilities capabilities, int limit)
    {
        lock (gate)
        {
            var pending = outbox.Values.Where(row => row.State is OutboxRecordState.Pending or OutboxRecordState.Retryable)
                .Where(row => row.Write.Kind == OutboxKinds.Continue || row.Write.WorkerWriterKey is not null)
                .Select(row => new WorkerBacklog(row.Write.WorkerWriterKey is null ? OutboxKinds.Continue : "publish",
                    row.Write.WorkerInstanceId is { } id && id != row.InstanceId.Value ? "target-mismatch" :
                        row.Write.WorkerWriterKey ?? Targets.GetValueOrDefault(row.InstanceId.Value).Definition ?? "missing",
                    CanClaim(row, capabilities) && (row.Write.Destination is null || row.Write.Destination == capabilities.Destination),
                    1, row.Write.WorkerEnqueuedAt));
            var starts = from row in inbox.Values
                         where row.State == InboxRecordState.Received
                         let key = PendingStartKey(row)
                         where key is not null
                         select new WorkerBacklog("start", key, capabilities.Definitions.Contains(key), 1, row.AcceptedAt);
            var subscribers = from row in definitionFanoutTargets.Values
                              where row.State == InboxRecordState.Received && row.Route?.Kind == InboxRouteKinds.SubscriptionTarget
                              let target = Targets.GetValueOrDefault(row.InstanceId!.Value)
                              let name = target.Definition ?? "missing"
                              let eligible = target.Eligible
                              select new WorkerBacklog("subscription", name, eligible, 1, row.AcceptedAt);
            return pending.Concat(starts).Concat(subscribers)
                .GroupBy(row => (row.Lane, Key: limit == 0 ? string.Empty : row.Key, row.Eligible))
                .Select(g => new WorkerBacklog(g.Key.Lane, g.Key.Key, g.Key.Eligible, g.LongCount(), g.Min(row => row.Oldest)))
                .OrderBy(row => row.Oldest).ThenBy(row => row.Key, StringComparer.Ordinal)
                .ThenBy(row => row.Lane, StringComparer.Ordinal).ThenBy(row => row.Eligible)
                .Take(limit == 0 ? 8 : limit).ToArray();
        }
    }

    // A missing live binding is never equivalent to a reader-free binding.
    // Decode only the fixed durable envelope and never fall back from a
    // damaged or unsupported checkpoint to an older, less restrictive start.
    internal WorkerActivation? ReadActivation(Guid instance)
    {
        var id = InstanceId.Parse(instance.ToString());
        try
        {
            if (checkpoints.TryGetValue(id, out var checkpoint))
            {
                if (checkpoint.ContentType != DurableExecutionEnvelopeV2.ContentType) return null;
                var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
                if (envelope.EnvelopeVersion != DurableExecutionEnvelopeV2.CurrentVersion ||
                    envelope.InstanceId?.Value != instance || envelope.PlanBinding?.DefinitionId is null ||
                    envelope.PlanBinding.DefinitionVersion is null || string.IsNullOrEmpty(envelope.PlanBinding.PlanFingerprint) ||
                    envelope.OwnedObligations is null || envelope.OwnedObligations.Any(o => o is null)) return null;
                return WorkerActivation.From(envelope);
            }
            if (streams.TryGetValue(new WorkflowStreamId(id), out var events) &&
                events.FirstOrDefault() is WorkflowStartedEvent start &&
                start.InstanceId?.Value == instance && start.DefinitionId is not null && start.DefinitionVersion is not null)
                return WorkerActivation.From(start);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidDataException or ArgumentException or FormatException)
        {
            // Leave the unbound record and wake intact for diagnosis.
        }
        return null;
    }

    /// <inheritdoc />
    public Task MarkPoisonedAsync(
        EventId eventId,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (inbox.TryGetValue(eventId, out var record) && record.State == expectedState &&
                record.State == InboxRecordState.Received && RecoveryRules.CanFail(record) &&
                !(record.Envelope?.Route.Kind is InboxRouteKinds.Subscriptions or InboxRouteKinds.DefinitionFanout &&
                    record.Route is null))
            {
                if (record.Envelope?.Route is
                        { Kind: InboxRouteKinds.StartOrDeliver, StartIdempotencyKey: { } startKey } &&
                    startIntents.TryGetValue(startKey, out var intent) &&
                    intent.State == InboxStartIntentState.Pending)
                {
                    Recovery.RejectStart(startKey, GetClaimTime());
                    startIntents[startKey] = intent with
                    {
                        State = InboxStartIntentState.Poisoned,
                        PoisonCode = code,
                        PoisonDetail = detail
                    };
                    foreach (var pending in inbox
                                 .Where(pair =>
                                     pair.Value.State == expectedState &&
                                     string.Equals(
                                         pair.Value.Envelope?.Route.StartIdempotencyKey,
                                         startKey,
                                         StringComparison.Ordinal))
                                 .ToArray())
                    {
                        inbox[pending.Key] = Recovery.Fail(pending.Value, code, detail, GetClaimTime(), unboundStart: true);
                    }

                    return Task.CompletedTask;
                }

                inbox[eventId] = Recovery.Fail(record, code, detail, GetClaimTime());
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task MarkPoisonedAsync(
        InboxRecordIdentity recordIdentity,
        InboxRecordState expectedState,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        cancellationToken.ThrowIfCancellationRequested();
        if (recordIdentity.TargetInstanceId is null)
        {
            return MarkPoisonedAsync(
                recordIdentity.EventId,
                expectedState,
                code,
                detail,
                cancellationToken);
        }

        var identityKind = ResolveInboxIdentityKind(recordIdentity);
        if (identityKind == InboxIdentityKind.Missing)
        {
            return Task.CompletedTask;
        }
        if (identityKind == InboxIdentityKind.Root)
        {
            return MarkPoisonedAsync(
                recordIdentity.EventId,
                expectedState,
                code,
                detail,
                cancellationToken);
        }

        lock (gate)
        {
            var key = (recordIdentity.EventId, recordIdentity.TargetInstanceId!);
            if (definitionFanoutTargets.TryGetValue(key, out var record) && record.State == expectedState)
            {
                definitionFanoutTargets[key] = Recovery.Fail(record, code, detail, GetClaimTime());
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RecordHandoffFailureAsync(
        EventId eventId,
        InboxRecordState expectedState,
        int expectedFailureCount,
        int maxFailureCount,
        DateTimeOffset retryNotBefore,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        ValidateHandoffFailureArguments(expectedFailureCount, maxFailureCount, code);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (!inbox.TryGetValue(eventId, out var record) ||
                record.Envelope?.Route.Kind is InboxRouteKinds.Subscriptions or InboxRouteKinds.DefinitionFanout && record.Route is null ||
                record.State != expectedState ||
                record.HandoffFailureCount != expectedFailureCount)
            {
                return Task.CompletedTask;
            }

            inbox[eventId] = Recovery.Fail(record, code, detail, GetClaimTime(), maxFailureCount, retryNotBefore);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RecordHandoffFailureAsync(
        InboxRecordIdentity recordIdentity,
        InboxRecordState expectedState,
        int expectedFailureCount,
        int maxFailureCount,
        DateTimeOffset retryNotBefore,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordIdentity);
        ValidateHandoffFailureArguments(expectedFailureCount, maxFailureCount, code);
        cancellationToken.ThrowIfCancellationRequested();
        if (recordIdentity.TargetInstanceId is null)
        {
            return RecordHandoffFailureAsync(
                recordIdentity.EventId,
                expectedState,
                expectedFailureCount,
                maxFailureCount,
                retryNotBefore,
                code,
                detail,
                cancellationToken);
        }

        var identityKind = ResolveInboxIdentityKind(recordIdentity);
        if (identityKind == InboxIdentityKind.Missing)
        {
            return Task.CompletedTask;
        }
        if (identityKind == InboxIdentityKind.Root)
        {
            return RecordHandoffFailureAsync(
                recordIdentity.EventId,
                expectedState,
                expectedFailureCount,
                maxFailureCount,
                retryNotBefore,
                code,
                detail,
                cancellationToken);
        }

        lock (gate)
        {
            var key = (recordIdentity.EventId, recordIdentity.TargetInstanceId!);
            if (!definitionFanoutTargets.TryGetValue(key, out var record) ||
                record.State != expectedState ||
                record.HandoffFailureCount != expectedFailureCount)
            {
                return Task.CompletedTask;
            }

            definitionFanoutTargets[key] = Recovery.Fail(record, code, detail, GetClaimTime(), maxFailureCount, retryNotBefore);
        }

        return Task.CompletedTask;
    }

    private InboxIdentityKind ResolveInboxIdentityKind(InboxRecordIdentity recordIdentity)
    {
        if (recordIdentity.TargetInstanceId is null)
        {
            return InboxIdentityKind.Root;
        }

        lock (gate)
        {
            if (definitionFanoutTargets.ContainsKey(
                    (recordIdentity.EventId, recordIdentity.TargetInstanceId)))
            {
                return InboxIdentityKind.FanoutTarget;
            }

            return inbox.TryGetValue(recordIdentity.EventId, out var directRecord) &&
                   directRecord.InstanceId?.Equals(recordIdentity.TargetInstanceId) == true
                ? InboxIdentityKind.Root
                : InboxIdentityKind.Missing;
        }
    }

    private static void ValidateHandoffFailureArguments(
        int expectedFailureCount,
        int maxFailureCount,
        string code)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedFailureCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFailureCount);
        if (expectedFailureCount >= maxFailureCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedFailureCount),
                expectedFailureCount,
                "The observed failure count must be below the terminal failure count.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(code);
    }

    private enum InboxIdentityKind
    {
        Missing,
        Root,
        FanoutTarget
    }

    /// <inheritdoc />
    public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult(startIdempotency.TryGetValue(idempotencyKey, out var record)
                ? Option<StartedWorkflowIdempotencyRecord>.Some(record)
                : Option<StartedWorkflowIdempotencyRecord>.None);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken cancellationToken)
    {
        return ClaimAsync(
            new OutboxClaimRequest(maxCount, default, OutboxClaimRequest.DirectLeaseDuration),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
        OutboxClaimRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.MaxCount);
        ThrowIfInvalidLease(request.LeaseDuration);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            var now = GetClaimTime();
            var until = now.Add(request.LeaseDuration);
            // Exclude by the persisted stream even for legacy or mismatched targets.
            var busy = outbox.Values
                .Where(row => row.Write.Kind == OutboxKinds.Continue && row.State == OutboxRecordState.Claimed &&
                              row.ClaimedUntil > now)
                .Select(row => row.InstanceId.Value)
                .ToHashSet();
            if (request.MaxCount > 0 && request.KindSelector?.Matches(OutboxKinds.WorkflowEvent) != false)
                RefuseUnsafeRedrives(request, now);
            var eligible = outbox.Values
                .Where(record => IsOutboxClaimable(record, now) &&
                    RecoveryRules.CanClaim(record.Write, request.Capabilities, now))
                .Where(record => request.KindSelector is null || request.KindSelector.Matches(record.Write.Kind))
                .Where(record => record.Write.Kind != "dag-run-ready-v1" || record.Write.RecipientHostId is null || record.Write.RecipientHostId == request.RecipientHostId)
                .Where(record => CanClaim(record, request.Capabilities, now))
                .Where(record => record.Write.Kind != OutboxKinds.Continue || !busy.Contains(record.InstanceId.Value))
                // Rotate released or retryable rows behind existing eligible peers.
                .OrderBy(record => request.Capabilities is null ? 0 : record.WorkerTurn);
            var selected = request.Grouping is { } grouping
                ? grouping.Select(eligible.ThenBy(row => row.Write.OutboxRecordId.Value),
                    static row => row.InstanceId.Value, static row => row.Write, request.MaxCount)
                : eligible.Where(row => request.Capabilities is null || row.Write.Kind != OutboxKinds.Continue ||
                    busy.Add(row.InstanceId.Value)).Take(request.MaxCount).ToList();

            // Stage the entire selection before mutating any attempt or turn.
            var turn = selected.Count == 0 ? 0L : outbox.Values.Max(r => r.WorkerTurn);
            var claimed = new OutboxWrite[selected.Count];
            for (var index = 0; index < selected.Count; index++)
            {
                var row = selected[index];
                var write = row.Write with { DispatchAttempt = checked(row.Write.DispatchAttempt + 1) };
                selected[index] = row with
                {
                    Write = write,
                    State = OutboxRecordState.Claimed,
                    WorkerTurn = checked(++turn),
                    ClaimedUntil = until
                };
                claimed[index] = CloneOutboxWrite(write) with
                {
                    ClaimedStreamId = write.Kind == OutboxKinds.Continue && request.Capabilities is not null
                        ? row.InstanceId.Value : null
                };
            }
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var row in selected)
                outbox[row.Write.OutboxRecordId] = row;

            return Task.FromResult<IReadOnlyList<OutboxWrite>>(claimed);
        }
    }

    /// <inheritdoc />
    public Task<Option<OutboxRecordState>> GetStateAsync(
        OutboxRecordId outboxRecordId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult(outbox.TryGetValue(outboxRecordId, out var record)
                ? Option<OutboxRecordState>.Some(record.State)
                : Option<OutboxRecordState>.None);
        }
    }

    /// <inheritdoc />
    public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(
        OutboxRecordId outboxRecordId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult(outbox.TryGetValue(outboxRecordId, out var record)
                ? Option<OutboxDispatchSnapshot>.Some(new OutboxDispatchSnapshot(record.State)
                {
                    PoisonCode = record.PoisonCode,
                    PoisonDetail = record.PoisonDetail
                })
                : Option<OutboxDispatchSnapshot>.None);
        }
    }

    /// <inheritdoc />
    public Task<bool> MarkAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        OutboxRecordState state,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (CurrentClaim(outboxRecordId, dispatchAttempt) is { } record)
            {
                if (record.Write.Kind == OutboxKinds.WorkflowEvent && record.Write.EventIdentity is not null &&
                    (record.Write.EnteredAttempt != dispatchAttempt ||
                     state is not (OutboxRecordState.Dispatched or OutboxRecordState.Retryable or OutboxRecordState.Poisoned)))
                    return Task.FromResult(false);
                if (record.Write.Kind == OutboxKinds.WorkflowEvent &&
                    state is OutboxRecordState.Retryable or OutboxRecordState.Poisoned)
                {
                    ExternalFailure(record, state == OutboxRecordState.Poisoned, "dispatch-failed", null);
                    return Task.FromResult(true);
                }

                outbox[outboxRecordId] = record with
                {
                    State = state,
                    ClaimedUntil = state == OutboxRecordState.Claimed ? record.ClaimedUntil : null
                };
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<bool> MarkPoisonedAsync(
        OutboxRecordId outboxRecordId,
        int dispatchAttempt,
        string code,
        string? detail,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (CurrentClaim(outboxRecordId, dispatchAttempt) is { } record)
            {
                if (record.Write.Kind == OutboxKinds.WorkflowEvent)
                {
                    if (record.Write.EventIdentity is not null && record.Write.EnteredAttempt != dispatchAttempt)
                    {
                        // Deserialization failed before adapter entry, under the current worker grant.
                        if (code != RecoveryRules.MaterializationFailed || WorkerSettlement.Current is null)
                            return Task.FromResult(false);
                        Refuse(record, code, GetClaimTime(), detail);
                        return Task.FromResult(true);
                    }
                    ExternalFailure(record, true, code, detail);
                    return Task.FromResult(true);
                }

                outbox[outboxRecordId] = record with
                {
                    State = OutboxRecordState.Poisoned,
                    ClaimedUntil = null,
                    PoisonCode = code,
                    PoisonDetail = detail
                };
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task<bool> ReleaseAsync(OutboxRecordId outboxRecordId, int dispatchAttempt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (CurrentClaim(outboxRecordId, dispatchAttempt) is { } record)
            {
                outbox[outboxRecordId] = record with
                {
                    State = OutboxRecordState.Retryable,
                    ClaimedUntil = null
                };
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public Task ApplyAsync(IReadOnlyList<ProjectionWrite> operations, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operations);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            ApplyProjectionOperations(operations);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<Option<WorkflowProjectionSnapshot>> GetAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult(summaries.TryGetValue(instanceId, out var snapshot)
                ? Option<WorkflowProjectionSnapshot>.Some(CloneSnapshot(snapshot))
                : Option<WorkflowProjectionSnapshot>.None);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        CorrelationId correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventName);
        ArgumentNullException.ThrowIfNull(correlationId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<WorkflowProjectionSnapshot>>(
                summaries.Values
                    .Where(snapshot => definitionId is null || snapshot.DefinitionId.Equals(definitionId))
                    .Where(snapshot => snapshot.ActiveWaits.Any(wait =>
                        wait.Subscription is null && string.Equals(wait.EventName, eventName.Value, StringComparison.Ordinal) &&
                        wait.CorrelationId.Equals(correlationId)))
                    .Select(CloneSnapshot)
                    .ToArray());
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(
        DefinitionId? definitionId,
        EventName eventName,
        EventContractVersion eventContractVersion,
        CorrelationId correlationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventName);
        ArgumentNullException.ThrowIfNull(eventContractVersion);
        ArgumentNullException.ThrowIfNull(correlationId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<WorkflowProjectionSnapshot>>(
                summaries.Values
                    .Where(snapshot => definitionId is null || snapshot.DefinitionId.Equals(definitionId))
                    .Where(snapshot => snapshot.ActiveWaits.Any(wait =>
                        wait.Subscription is null && string.Equals(wait.EventName, eventName.Value, StringComparison.Ordinal) &&
                        wait.EventContractVersion == eventContractVersion.Value &&
                        wait.CorrelationId.Equals(correlationId)))
                    .Select(CloneSnapshot)
                    .ToArray());
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<WorkflowProjectionSnapshot>>(
                summaries.Values.Select(CloneSnapshot).ToArray());
        }
    }

    public Task<IReadOnlyList<TimerClaim>> ClaimTimersAsync(
        int maxCount, TimeSpan leaseDuration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(StoredTimerSchedule.Claim(timers, GetClaimTime(), maxCount, leaseDuration));
    }

    public Task<bool> SettleTimerAsync(TimerClaim claim, bool complete, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(StoredTimerSchedule.Settle(timers, GetClaimTime(), claim, complete));
    }

    /// <inheritdoc />
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            dispatched.Add(CloneOutboxWrite(record));
        }

        return Task.FromResult(DispatchResult.Success);
    }

    public Task RefreshStuckStateAsync(
        WorkflowOperatorStatisticsRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            MarkStuckInstances(request);
        }

        return Task.CompletedTask;
    }

    public Task<WorkflowOperatorStatistics> GetOperatorStatisticsAsync(CancellationToken cancellationToken) =>
        ReadStatisticsAsync(null, cancellationToken);

    internal Task<WorkflowOperatorStatistics> ReadStatisticsAsync(
        WorkflowOperatorStatisticsRequest? observation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            var cutoff = observation?.ObservedAt.Subtract(observation.StuckThreshold);
            bool IsStuck(WorkflowProjectionSnapshot snapshot) => cutoff is { } instant
                ? IHostedOperatorStatistics.IsInactive(snapshot, instant)
                : snapshot.IsStuck;

            var groups = summaries.Values
                .GroupBy(snapshot => new
                {
                    snapshot.DefinitionId,
                    snapshot.DefinitionVersion,
                    snapshot.Status
                })
                .OrderBy(group => group.Key.DefinitionId.Value)
                .ThenBy(group => group.Key.DefinitionVersion.Value)
                .ThenBy(group => group.Key.Status)
                .Select(group => new WorkflowOperatorStatisticsGroup(
                    group.Key.DefinitionId,
                    group.Key.DefinitionVersion,
                    group.Key.Status,
                    group.LongCount()))
                .ToArray();
            var pressure = new WorkflowOperationalPressure
            {
                ActiveInstanceCount = summaries.Values.LongCount(snapshot => IsActive(snapshot.InstanceId)),
                StuckInstanceCount = summaries.Values.LongCount(IsStuck),
                ActiveWaitCount = summaries.Values.Sum(snapshot => (long)snapshot.ActiveWaits.Count),
                StreamEventCount = streams.Values.Sum(stream => (long)stream.Count),
                CheckpointCount = checkpoints.Count,
                CheckpointLag = streams
                    .Select(stream => Math.Max(
                        0,
                        stream.Value.Count - (checkpoints.TryGetValue(stream.Key.InstanceId, out var checkpoint)
                            ? checkpoint.StreamVersion.Value
                            : 0)))
                    .DefaultIfEmpty()
                    .Max(),
                ContinuationPendingCount = CountOutbox(OutboxKinds.Continue, OutboxRecordState.Pending),
                ContinuationRetryableCount = CountOutbox(OutboxKinds.Continue, OutboxRecordState.Retryable),
                ContinuationClaimedCount = CountOutbox(OutboxKinds.Continue, OutboxRecordState.Claimed),
                ContinuationPoisonedCount = CountOutbox(OutboxKinds.Continue, OutboxRecordState.Poisoned),
                ExternalOutboxPendingCount = CountExternalOutbox(OutboxRecordState.Pending),
                ExternalOutboxRetryableCount = CountExternalOutbox(OutboxRecordState.Retryable),
                ExternalOutboxClaimedCount = CountExternalOutbox(OutboxRecordState.Claimed),
                ExternalOutboxPoisonedCount = CountExternalOutbox(OutboxRecordState.Poisoned),
                InternalDagPendingCount = outbox.Values.LongCount(r => r.State == OutboxRecordState.Pending &&
                    (r.Write.Kind is "dag-child-start-v1" or "dag-child-join-v1" or "dag-child-cancel-v1" ||
                     r.Write.Kind == "dag-run-ready-v1" && r.Write.RecipientHostId is null)),
                InternalDagRetryableCount = outbox.Values.LongCount(r => r.State == OutboxRecordState.Retryable &&
                    (r.Write.Kind is "dag-child-start-v1" or "dag-child-join-v1" or "dag-child-cancel-v1" ||
                     r.Write.Kind == "dag-run-ready-v1" && r.Write.RecipientHostId is null)),
                InternalDagClaimedCount = outbox.Values.LongCount(r => r.State == OutboxRecordState.Claimed &&
                    (r.Write.Kind is "dag-child-start-v1" or "dag-child-join-v1" or "dag-child-cancel-v1" ||
                     r.Write.Kind == "dag-run-ready-v1" && r.Write.RecipientHostId is null)),
                InternalDagPoisonedCount = outbox.Values.LongCount(r => r.State == OutboxRecordState.Poisoned &&
                    (r.Write.Kind is "dag-child-start-v1" or "dag-child-join-v1" or "dag-child-cancel-v1" ||
                     r.Write.Kind == "dag-run-ready-v1" && r.Write.RecipientHostId is null)),
                DagObserverPendingCount = outbox.Values.LongCount(r => r.State == OutboxRecordState.Pending && r.Write.Kind == "dag-run-ready-v1" && r.Write.RecipientHostId is not null),
                DagObserverRetryableCount = outbox.Values.LongCount(r => r.State == OutboxRecordState.Retryable && r.Write.Kind == "dag-run-ready-v1" && r.Write.RecipientHostId is not null),
                DagObserverClaimedCount = outbox.Values.LongCount(r => r.State == OutboxRecordState.Claimed && r.Write.Kind == "dag-run-ready-v1" && r.Write.RecipientHostId is not null),
                DagObserverPoisonedCount = outbox.Values.LongCount(r => r.State == OutboxRecordState.Poisoned && r.Write.Kind == "dag-run-ready-v1" && r.Write.RecipientHostId is not null)
            };
            return Task.FromResult(new WorkflowOperatorStatistics
            {
                ProviderName = OrcaCoreDiagnostics.SqlServerProviderName,
                Groups = groups,
                StuckGroups = summaries.Values
                    .Where(IsStuck)
                    .GroupBy(snapshot => snapshot.DefinitionId)
                    .OrderBy(group => group.Key.Value)
                    .Select(group => new WorkflowOperatorStuckGroup(group.Key, group.LongCount()))
                    .ToArray(),
                ActiveWaitGroups = summaries.Values
                    .SelectMany(snapshot => snapshot.ActiveWaits.Select(wait => new
                    {
                        snapshot.DefinitionId,
                        EventName = global::OrcaCore.EventName.Create(wait.EventName)
                    }))
                    .GroupBy(wait => new { wait.DefinitionId, wait.EventName })
                    .OrderBy(group => group.Key.DefinitionId.Value)
                    .ThenBy(group => group.Key.EventName.Value, StringComparer.Ordinal)
                    .Select(group => new WorkflowOperatorActiveWaitGroup(
                        group.Key.DefinitionId,
                        group.Key.EventName,
                        group.LongCount()))
                    .ToArray(),
                Pressure = pressure
            });
        }
    }

    public Task<WorkflowProviderMaintenanceResult> ArchiveForMaintenanceAsync(
        WorkflowProviderMaintenanceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (!summaries.ContainsKey(request.InstanceId))
            {
                return Task.FromResult(new WorkflowProviderMaintenanceResult(
                    WorkflowProviderMaintenanceDisposition.NotFound));
            }

            if (IsActive(request.InstanceId))
            {
                return Task.FromResult(Rejected(WorkflowProviderMaintenanceBlocker.ActiveInstance));
            }

            if (FindMaintenanceBlocker(request.InstanceId) is { } blocker)
                return Task.FromResult(Rejected(blocker));

            summaries[request.InstanceId] = summaries[request.InstanceId] with
            {
                ArchivedAt = request.RequestedAt
            };
            return Task.FromResult(new WorkflowProviderMaintenanceResult(
                WorkflowProviderMaintenanceDisposition.Archived));
        }
    }

    public Task<WorkflowProviderMaintenanceResult> PurgeForMaintenanceAsync(
        WorkflowProviderMaintenanceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (gate)
        {
            if (!summaries.ContainsKey(request.InstanceId) &&
                !streams.ContainsKey(new WorkflowStreamId(request.InstanceId)))
            {
                return Task.FromResult(new WorkflowProviderMaintenanceResult(
                    WorkflowProviderMaintenanceDisposition.NotFound));
            }

            if (FindMaintenanceBlocker(request.InstanceId) is { } blocker)
            {
                return Task.FromResult(Rejected(blocker));
            }

            DeleteInstanceData(request.InstanceId);
            return Task.FromResult(new WorkflowProviderMaintenanceResult(
                WorkflowProviderMaintenanceDisposition.Purged));
        }
    }

    public Task<WorkflowProviderMaintenanceInspection> InspectForMaintenanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            var exists = summaries.TryGetValue(instanceId, out var snapshot) ||
                streams.ContainsKey(new WorkflowStreamId(instanceId));
            return Task.FromResult(new WorkflowProviderMaintenanceInspection(
                exists,
                snapshot?.ArchivedAt,
                exists ? FindMaintenanceBlocker(instanceId) : null));
        }
    }

    private long CountOutbox(string kind, OutboxRecordState state) =>
        outbox.Values.LongCount(record =>
            string.Equals(record.Write.Kind, kind, StringComparison.Ordinal) && record.State == state);

    private long CountExternalOutbox(OutboxRecordState state) =>
        outbox.Values.LongCount(record =>
            !string.Equals(record.Write.Kind, OutboxKinds.Continue, StringComparison.Ordinal) &&
            record.Write.Kind is not ("dag-child-start-v1" or "dag-child-join-v1" or "dag-child-cancel-v1" or "dag-run-ready-v1") && record.State == state);

    private void MarkStuckInstances(WorkflowOperatorStatisticsRequest request)
    {
        var cutoff = request.ObservedAt.Subtract(request.StuckThreshold);
        foreach (var (instanceId, snapshot) in summaries.ToArray())
        {
            if (snapshot.IsStuck || !IHostedOperatorStatistics.IsInactive(snapshot, cutoff))
            {
                continue;
            }

            summaries[instanceId] = snapshot with
            {
                IsStuck = true,
                StuckDetectedAt = snapshot.StuckDetectedAt ?? request.ObservedAt
            };
        }
    }

    private WorkflowProviderMaintenanceBlocker? FindMaintenanceBlocker(InstanceId instanceId)
    {
        if (IsActive(instanceId))
        {
            return WorkflowProviderMaintenanceBlocker.ActiveInstance;
        }

        if (DeliveryRecords().Any(record =>
                record.InstanceId?.Equals(instanceId) == true && record.State == InboxRecordState.Received))
        {
            return WorkflowProviderMaintenanceBlocker.PendingInboxDelivery;
        }

        var states = outbox.Values
            .Where(record => record.InstanceId.Equals(instanceId))
            .Where(record => record.State != OutboxRecordState.Poisoned || record.Write.Kind != OutboxKinds.WorkflowEvent ||
                recovery.Protects(instanceId.Value))
            .Select(record => record.State)
            .ToHashSet();
        if (states.Contains(OutboxRecordState.Claimed))
        {
            return WorkflowProviderMaintenanceBlocker.ClaimedOutboxDispatch;
        }

        if (states.Contains(OutboxRecordState.Pending) || states.Contains(OutboxRecordState.Retryable))
        {
            return WorkflowProviderMaintenanceBlocker.PendingOutboxDispatch;
        }

        if (states.Contains(OutboxRecordState.Poisoned))
            return WorkflowProviderMaintenanceBlocker.PoisonedOutboxDispatch;
        return recovery.Protects(instanceId.Value) ? WorkflowProviderMaintenanceBlocker.PendingInboxDelivery : null;
    }

    private static WorkflowProviderMaintenanceResult Rejected(WorkflowProviderMaintenanceBlocker blocker) =>
        new(WorkflowProviderMaintenanceDisposition.Rejected, blocker);

    private List<DurableWorkflowEvent> GetStream(WorkflowStreamId streamId)
    {
        if (!streams.TryGetValue(streamId, out var stream))
        {
            stream = [];
            streams.Add(streamId, stream);
        }

        return stream;
    }

    private void ApplyInboxOperations(InstanceId instanceId, IEnumerable<InboxWrite> operations)
    {
        foreach (var operation in operations)
        {
            if (operation.TargetInstanceId is { } fanoutTarget &&
                definitionFanoutTargets.TryGetValue((operation.EventId, fanoutTarget), out var fanoutRecord))
            {
                if (operation.ExpectedState is null || fanoutRecord.State == operation.ExpectedState)
                {
                    definitionFanoutTargets[(operation.EventId, fanoutTarget)] = fanoutRecord with
                    {
                        MatchedWaitId = fanoutRecord.MatchedWaitId ?? operation.MatchedWaitId,
                        MatchedWaitSequence = fanoutRecord.MatchedWaitSequence ?? operation.MatchedWaitSequence,
                        Revision = fanoutRecord.Revision + 1,
                        State = fanoutRecord.State == InboxRecordState.Applied
                            ? fanoutRecord.State
                            : operation.State
                    };
                }

                continue;
            }

            if (inbox.TryGetValue(operation.EventId, out var existing))
            {
                inbox[operation.EventId] = existing with
                {
                    MatchedWaitId = existing.MatchedWaitId ?? operation.MatchedWaitId,
                    MatchedWaitSequence = existing.MatchedWaitSequence ?? operation.MatchedWaitSequence,
                    Revision = existing.Revision + 1,
                    State = existing.State == InboxRecordState.Applied
                        ? existing.State
                        : operation.State,
                    InstanceId = operation.TargetInstanceId ?? existing.InstanceId
                };
                continue;
            }

            if (string.IsNullOrWhiteSpace(operation.EnvelopeFingerprint))
            {
                throw new InvalidOperationException(
                    $"Initial inbox write '{operation.EventId}' for instance '{instanceId}' " +
                    "must carry an envelope fingerprint.");
            }

            inbox[operation.EventId] = new InboxRecord(
                instanceId,
                operation.EventId,
                operation.EnvelopeFingerprint,
                operation.State)
            {
                Envelope = CloneEnvelope(operation.Envelope),
                AcceptanceSequence = ++nextInboxAcceptanceSequence
            };
        }
    }

    private bool TryGetInboxOperationRecord(InboxWrite operation, out InboxRecord record)
    {
        if (operation.TargetInstanceId is { } targetInstanceId &&
            definitionFanoutTargets.TryGetValue((operation.EventId, targetInstanceId), out record!))
        {
            return true;
        }

        if (!inbox.TryGetValue(operation.EventId, out record!))
        {
            record = null!;
            return false;
        }

        if (record.Envelope?.Route.Kind == InboxRouteKinds.Subscriptions && record.Route is null ||
            string.Equals(
                record.Envelope?.Route.Kind,
                InboxRouteKinds.DefinitionFanout,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Fanout inbox transition '{operation.EventId}' for instance " +
                $"'{operation.TargetInstanceId}' is outside the committed target snapshot.");
        }

        return true;
    }

    private long CurrentRouteRevision(InboxRouteKey route) =>
        inboxRouteRevisions.TryGetValue(route, out var revision) ? revision : 0;

    private void AdvanceInboxRoutes(IEnumerable<InboxRouteMutation> mutations)
    {
        foreach (var mutation in mutations)
        {
            inboxRouteRevisions[mutation.Route] = mutation.ExpectedRevision + 1;
        }
    }

    private static InboxRouteKey CreateInboxRoute(DurableEventEnvelope envelope) =>
        envelope.Route.Kind switch
        {
            InboxRouteKinds.Direct => InboxRouteKey.Direct(
                envelope.Route.InstanceId ?? throw new InvalidOperationException("A direct inbox route requires an instance."),
                EventName.Create(envelope.EventName),
                new EventContractVersion(envelope.EventContractVersion),
                envelope.CorrelationId),
            InboxRouteKinds.Correlation => InboxRouteKey.Correlation(
                envelope.Route.DefinitionId ?? throw new InvalidOperationException("A correlation inbox route requires a definition."),
                EventName.Create(envelope.EventName),
                new EventContractVersion(envelope.EventContractVersion),
                envelope.CorrelationId),
            _ => throw new NotSupportedException(
                $"Inbox buffering for route '{envelope.Route.Kind}' is owned by a later Section 7B task.")
        };

    private IEnumerable<InboxRecord> DeliveryRecords() =>
        inbox.Values
            .Where(record => record.Envelope?.Route.Kind != InboxRouteKinds.DefinitionFanout &&
                !(record.Envelope?.Route.Kind == InboxRouteKinds.Subscriptions && record.Route is null))
            .Concat(definitionFanoutTargets.Values);

    private IReadOnlyList<InstanceId> LoadDefinitionFanoutTargetIds(EventId eventId) =>
        definitionFanoutTargets.Keys
            .Where(key => key.EventId.Equals(eventId))
            .Select(key => key.InstanceId)
            .OrderBy(instanceId => instanceId.Value)
            .ToArray();

    private static DurableEventEnvelope? CloneEnvelope(DurableEventEnvelope? envelope)
    {
        return envelope is null
            ? null
            : envelope with
            {
                Payload = envelope.Payload is null ? null : [.. envelope.Payload],
                Route = envelope.Route with
                {
                    WorkflowInputPayload = envelope.Route.WorkflowInputPayload is null
                        ? null
                        : [.. envelope.Route.WorkflowInputPayload]
                }
            };
    }

    private static InboxAcceptanceCommitResult ClassifyInboxAcceptance(
        InboxRecord existing,
        string envelopeFingerprint) =>
        new(
            string.Equals(existing.EnvelopeFingerprint, envelopeFingerprint, StringComparison.Ordinal)
                ? InboxAcceptanceCommitDisposition.Duplicate
                : InboxAcceptanceCommitDisposition.Conflict,
            CloneInboxRecord(existing));

    private static void ValidateStartOrDeliverRoute(InboxStartOrDeliverAcceptance request)
    {
        var route = request.Acceptance.Envelope.Route;
        if (!string.Equals(route.Kind, InboxRouteKinds.StartOrDeliver, StringComparison.Ordinal) ||
            !Equals(route.DefinitionId, request.DefinitionId) ||
            !Equals(route.DefinitionVersion, request.DefinitionVersion) ||
            !string.Equals(route.StartIdempotencyKey, request.StartIdempotencyKey, StringComparison.Ordinal) ||
            !string.Equals(route.WorkflowInputContentType, request.WorkflowInputContentType, StringComparison.Ordinal) ||
            route.WorkflowInputPayload is null ||
            !route.WorkflowInputPayload.AsSpan().SequenceEqual(request.WorkflowInputPayload))
        {
            throw new ArgumentException(
                "Start-or-deliver acceptance must match the normalized envelope route.",
                nameof(request));
        }
    }

    private bool TryCreateStartConflict(
        InboxStartOrDeliverAcceptance request,
        out InboxStartBindingConflict? conflict)
    {
        if (startIdempotency.TryGetValue(request.StartIdempotencyKey, out var started) &&
            !MatchesStartBinding(
                started.DefinitionId,
                started.DefinitionVersion,
                started.InputFingerprint,
                started.InputSchemaDigest,
                request))
        {
            conflict = new InboxStartBindingConflict(
                started.DefinitionId,
                started.DefinitionVersion,
                started.DefinitionFingerprint,
                started.InputFingerprint,
                request.DefinitionId,
                request.DefinitionVersion,
                request.WorkflowInputFingerprint);
            return true;
        }

        if (startIntents.TryGetValue(request.StartIdempotencyKey, out var intent) &&
            (!MatchesStartBinding(
                 intent.DefinitionId,
                 intent.DefinitionVersion,
                 intent.WorkflowInputFingerprint,
                 intent.WorkflowInputSchemaDigest,
                 request) ||
             intent.State == InboxStartIntentState.Poisoned))
        {
            conflict = new InboxStartBindingConflict(
                intent.DefinitionId,
                intent.DefinitionVersion,
                intent.DefinitionFingerprint,
                intent.WorkflowInputFingerprint,
                request.DefinitionId,
                request.DefinitionVersion,
                request.WorkflowInputFingerprint);
            return true;
        }

        conflict = null;
        return false;
    }

    private static bool MatchesStartBinding(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        string inputFingerprint,
        string? inputSchemaDigest,
        InboxStartOrDeliverAcceptance request) =>
        inputSchemaDigest == request.Acceptance.Envelope.Route.WorkflowInputSchemaDigest &&
        definitionId.Equals(request.DefinitionId) &&
        definitionVersion.Equals(request.DefinitionVersion) &&
        string.Equals(inputFingerprint, request.WorkflowInputFingerprint, StringComparison.Ordinal);

    private string? FindIncompatiblePendingStart(IReadOnlyList<StartIdempotencyWrite> operations)
    {
        foreach (var operation in operations)
        {
            if (!startIntents.TryGetValue(operation.IdempotencyKey, out var intent))
            {
                continue;
            }

            if (intent.State == InboxStartIntentState.Poisoned ||
                !intent.DefinitionId.Equals(operation.DefinitionId) ||
                !intent.DefinitionVersion.Equals(operation.DefinitionVersion) ||
                intent.WorkflowInputSchemaDigest != operation.InputSchemaDigest ||
                !string.Equals(intent.WorkflowInputFingerprint, operation.InputFingerprint, StringComparison.Ordinal))
            {
                return operation.IdempotencyKey;
            }
        }

        return null;
    }

    private void MaterializePendingStarts(IEnumerable<StartIdempotencyWrite> operations)
    {
        foreach (var operation in operations)
        {
            if (!startIntents.TryGetValue(operation.IdempotencyKey, out var intent) ||
                intent.State == InboxStartIntentState.Materialized)
            {
                continue;
            }

            startIntents[operation.IdempotencyKey] = intent with
            {
                State = InboxStartIntentState.Materialized,
                InstanceId = operation.InstanceId,
                DefinitionFingerprint = operation.DefinitionFingerprint
            };
            foreach (var pair in inbox
                         .Where(pair =>
                             pair.Value.State == InboxRecordState.Received &&
                             pair.Value.InstanceId is null &&
                             string.Equals(
                                 pair.Value.Envelope?.Route.StartIdempotencyKey,
                                 operation.IdempotencyKey,
                                 StringComparison.Ordinal))
                         .ToArray())
            {
                var envelope = pair.Value.Envelope ?? throw new InvalidOperationException(
                    "A pending start event must retain its normalized envelope.");
                var route = InboxRouteKey.Direct(
                    operation.InstanceId,
                    EventName.Create(envelope.EventName),
                    new EventContractVersion(envelope.EventContractVersion),
                    envelope.CorrelationId);
                inbox[pair.Key] = pair.Value with
                {
                    InstanceId = operation.InstanceId,
                    Revision = pair.Value.Revision + 1,
                    Route = route
                };
                inboxRouteRevisions[route] = CurrentRouteRevision(route) + 1;
            }
        }
    }

    private static InboxStartIntentRecord CloneStartIntent(InboxStartIntentRecord intent) =>
        intent with { WorkflowInputPayload = [.. intent.WorkflowInputPayload] };

    private void ApplyStartIdempotencyOperations(IEnumerable<StartIdempotencyWrite> operations)
    {
        foreach (var operation in operations)
        {
            startIdempotency.TryAdd(
                operation.IdempotencyKey,
                new StartedWorkflowIdempotencyRecord(
                    operation.IdempotencyKey,
                     operation.InstanceId,
                     operation.DefinitionId,
                     operation.DefinitionVersion,
                     operation.DefinitionFingerprint,
                     operation.InputFingerprint)
                {
                    InputSchemaDigest = operation.InputSchemaDigest,
                    ContractDigest = operation.ContractDigest
                });
        }
    }

    private string? FindConflictingStartIdempotencyKey(IReadOnlyList<StartIdempotencyWrite> operations)
    {
        return operations
            .Select(operation => operation.IdempotencyKey)
            .GroupBy(key => key, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1 || startIdempotency.ContainsKey(group.Key))
            ?.Key;
    }

    private void ApplyProjectionOperations(IEnumerable<ProjectionWrite> operations)
    {
        foreach (var operation in operations)
        {
            projections.Add(operation);
            if (operation.InstanceSnapshot is { } snapshot)
            {
                var archivedAt = summaries.TryGetValue(operation.InstanceId, out var existing)
                    ? existing.ArchivedAt
                    : snapshot.ArchivedAt;
                summaries[operation.InstanceId] = CloneSnapshot(snapshot with { ArchivedAt = archivedAt });
            }

            if (operation.Kind == ProjectionOperationKind.AppendHistory && operation.History is { } entry)
            {
                history.Add(entry);
            }
        }
    }

    private static WorkflowProjectionSnapshot CloneSnapshot(WorkflowProjectionSnapshot snapshot)
    {
        return snapshot with
        {
            ActiveWaits = snapshot.ActiveWaits.Select(CloneActiveWait).ToArray()
        };
    }

    private static InboxRecord CloneInboxRecord(InboxRecord record)
    {
        return record with
        {
            Envelope = record.Envelope is null ? null : CloneEnvelope(record.Envelope),
            Route = record.Route
        };
    }

    private static WorkflowProjectionActiveWaitSnapshot CloneActiveWait(
        WorkflowProjectionActiveWaitSnapshot snapshot)
    {
        return snapshot with { Subscription = WorkflowWriteSet.Detach(snapshot.Subscription) };
    }

    private static OutboxWrite CloneOutboxWrite(OutboxWrite record)
    {
        return record with { Payload = [.. record.Payload] };
    }

    private static CheckpointWrite CloneCheckpointWrite(CheckpointWrite checkpoint)
    {
        return checkpoint with
        {
            Payload = [.. checkpoint.Payload],
            RuntimeState = CloneRuntimeState(checkpoint.RuntimeState)
        };
    }

    private static WorkflowRuntimeCheckpointState CloneRuntimeState(WorkflowRuntimeCheckpointState state)
    {
        return new WorkflowRuntimeCheckpointState
        {
            CreatedAt = state.CreatedAt,
            UpdatedAt = state.UpdatedAt,
            ActiveTimers = state.ActiveTimers.Select(timer => timer with { }).ToArray(),
            ActiveWaits = state.ActiveWaits.Select(wait => wait with { Subscription = WorkflowWriteSet.Detach(wait.Subscription) }).ToArray(),
            ActiveResourceTickets = state.ActiveResourceTickets.Select(ticket => ticket with { }).ToArray(),
            PendingResumes = state.PendingResumes.Select(pending => pending with
            {
                Payload = pending.Payload?.ToArray()
            }).ToArray(),
            ContinuationFailureCount = state.ContinuationFailureCount,
            ContinuationFailurePositionStreamVersion = state.ContinuationFailurePositionStreamVersion,
            ContinuationRetryNotBefore = state.ContinuationRetryNotBefore
        };
    }

    private bool IsActive(InstanceId instanceId)
    {
        return summaries.TryGetValue(instanceId, out var snapshot) && snapshot.Status is
            global::OrcaCore.WorkflowInstanceStatus.Pending or
            global::OrcaCore.WorkflowInstanceStatus.Running or
            global::OrcaCore.WorkflowInstanceStatus.Waiting or
            global::OrcaCore.WorkflowInstanceStatus.CancellationRequested;
    }

    private static bool IsTerminal(global::OrcaCore.WorkflowInstanceStatus status) =>
        status is global::OrcaCore.WorkflowInstanceStatus.Completed or
            global::OrcaCore.WorkflowInstanceStatus.Failed or
            global::OrcaCore.WorkflowInstanceStatus.TimedOut or
            global::OrcaCore.WorkflowInstanceStatus.Cancelled or
            global::OrcaCore.WorkflowInstanceStatus.Terminated;

    private bool HasClaimedOutbox(InstanceId instanceId)
    {
        return outbox.Values.Any(record =>
            record.InstanceId.Equals(instanceId) &&
            record.State == OutboxRecordState.Claimed);
    }

    private void DeleteInstanceData(InstanceId instanceId)
    {
        summaries.Remove(instanceId);
        checkpoints.Remove(instanceId);
        streams.Remove(new WorkflowStreamId(instanceId));
        foreach (var timerId in timers.Values
            .Where(timer => timer.Request.InstanceId.Equals(instanceId))
            .Select(timer => timer.Request.TimerId)
            .ToArray())
        {
            timers.Remove(timerId);
        }

        var purgedHistoryIds = projections
            .Where(operation => operation.InstanceId.Equals(instanceId) && operation.History is not null)
            .Select(operation => operation.History!.HistoryId)
            .ToHashSet();
        history.RemoveAll(entry => purgedHistoryIds.Contains(entry.HistoryId));
        foreach (var recordId in outbox.Values
            .Where(record => record.InstanceId.Equals(instanceId))
            .Select(record => record.Write.OutboxRecordId)
            .ToArray())
        {
            outbox.Remove(recordId);
        }
    }

    private StoredOutboxRecord? CurrentClaim(OutboxRecordId id, int attempt)
    {
        if (attempt <= 0 || !outbox.TryGetValue(id, out var record) ||
            record.State != OutboxRecordState.Claimed || record.Write.DispatchAttempt != attempt ||
            !RecoveryRules.CanSettle(record.Write))
            return null;
        if (record.ClaimedUntil > GetClaimTime()) return record;
        // Retire the expired lease permanently. A later clock rollback cannot restore it.
        outbox[id] = record with { ClaimedUntil = null };
        return null;
    }

    private bool CanClaim(StoredOutboxRecord row, WorkerCapabilities? capabilities, DateTimeOffset? now = null)
    {
        if (row.Write.WorkerWriterKey is { } writer && capabilities?.Writers.Contains(writer) != true)
            return false;
        if (row.Write.Kind != OutboxKinds.Continue || capabilities is null)
            return row.Write.WorkerInstanceId is null;
        // An untagged wake needs the same execution and reader proof as a tagged one.
        return (row.Write.WorkerInstanceId is null || row.Write.WorkerInstanceId == row.InstanceId.Value) &&
            !(row.Write.RetryNotBefore > now) &&
            (row.Write.Destination is null || row.Write.Destination == capabilities.Destination) &&
            Targets.GetValueOrDefault(row.InstanceId.Value).Eligible;
    }

    private static bool IsOutboxClaimable(StoredOutboxRecord record, DateTimeOffset claimedAt)
    {
        return record.State is OutboxRecordState.Pending or OutboxRecordState.Retryable ||
            (record.State == OutboxRecordState.Claimed &&
                (record.ClaimedUntil is null || record.ClaimedUntil <= claimedAt));
    }

    private static void ThrowIfInvalidLease(TimeSpan leaseDuration)
    {
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), leaseDuration, "Lease duration must be positive.");
        }
    }

}
