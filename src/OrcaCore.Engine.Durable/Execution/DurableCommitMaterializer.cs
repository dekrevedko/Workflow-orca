using System.Text.Json;
using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Internal;

using DurableWorkflowEvent = global::OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Engine.Durable.Execution;

using WorkflowStatus = global::OrcaCore.WorkflowInstanceStatus;

internal sealed class DurableCommitMaterializer(Func<bool>? workerSelection = null)
{
    // A returned protected root failure is elected before the exact ticket
    // release. Its runnable position owns only the outstanding cleanup.
    internal static bool HasPendingFailure(DurableExecutionEnvelopeV2 envelope) =>
        envelope.PendingRegistrationFailure is not null ||
        envelope.Fibers.Any(fiber => fiber.FiberId == envelope.RootFiberId &&
            (fiber.Phase == DurableFiberPhase.Runnable ||
             fiber.Blocked?.Reason == DurableFiberBlockedReason.Settlement) &&
            fiber.Failure is not null && !fiber.AttemptInFlight);

    // A missing binding is valid only for a readable, unprotected position.
    // Invalid persisted identifiers can fail in their converters before the
    // serializer constructs the envelope.
    internal static DurableExecutionEnvelopeV2? ReadPosition(InstanceId instance, CheckpointWrite checkpoint)
    {
        if (!instance.Equals(checkpoint.InstanceId) ||
            checkpoint.ContentType != DurableExecutionEnvelopeV2.ContentType) return null;
        try
        {
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            return instance.Equals(envelope.InstanceId) && envelope.PlanBinding is not null &&
                envelope.Fibers is { } fibers && !fibers.Contains(null) &&
                envelope.OwnedObligations is { } leases && !leases.Contains(null) ? envelope : null;
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    internal static bool RequiresProtectedPosition(DurableExecutionEnvelopeV2? position) =>
        position is not null && (position.PlanBinding?.ProtectedPolicyDigest is not null ||
            position.OwnedObligations.Any(o => o.Kind == DurableOwnedObligationKind.Resource && o.ProtectionToken is not null));

    internal ProviderCommitBatch CreateBatch(
        InstanceId instanceId,
        StreamVersion expectedVersion,
        DurableDecision decision,
        DurableWorkflowAggregate aggregate,
        DurableInboxDelivery? inboxDelivery,
        DurableLifecyclePublicationContext? lifecycleContext = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(aggregate);

        Dictionary<string, AttemptPosition> Attempts(DurableExecutionEnvelopeV2 position) =>
            position.Fibers
                .Where(fiber => (fiber.AttemptInFlight || fiber.RetryAttempt > 1) && fiber.LogicalOperationKey is not null)
                .ToDictionary(fiber => fiber.LogicalOperationKey!, fiber => fiber.AttemptInFlight
                    ? new AttemptPosition(position.ContinueAsNewGeneration, Math.Max(1, fiber.RetryAttempt), fiber.TimeoutDeadline)
                    {
                        DispatchAdmitted = DurableInstanceOwner.For(instanceId)?.ProtectedAdmission == fiber.LogicalOperationKey
                            ? false : null
                    }
                    // Retain the exact preceding admission through timer wakeups and
                    // capacity waits. Eligibility alone grants no dispatch authority.
                    : new AttemptPosition(position.ContinueAsNewGeneration, fiber.RetryAttempt - 1, null)
                        { AwaitingRetry = true }, StringComparer.Ordinal);

        OrdinaryParking? parking = null;
        if (decision.Parking is { } wait)
        {
            var alternative = DurableExecutionEnvelopeV2.Deserialize(wait.Checkpoint.Payload);
            parking = new(wait.Id, wait.Checkpoint, Attempts(alternative),
                alternative.Fibers.Any(f => f.Phase == DurableFiberPhase.Runnable), wait.Visit);
        }
        var projectionOperations = aggregate.CreateProjectionWrites(decision.Events, decision.Checkpoint);
        var position = decision.Checkpoint is { ContentType: DurableExecutionEnvelopeV2.ContentType } checkpoint
            ? DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload) : null;
        // Recovery may construct a materializer without a local definition registry.
        // The persisted binding is authoritative for those continuations too.
        var select = workerSelection?.Invoke() ?? (position?.PlanBinding.ContractDigest is not null);
        var start = decision.Events.OfType<WorkflowStartedEvent>().SingleOrDefault();
        var activation = !select ? null : position is not null ? WorkerActivation.From(position) :
            start is not null ? WorkerActivation.From(start) : null;
        return new ProviderCommitBatch
        {
            Activation = activation,
            Ordinary = decision.Ordinary,
            Parking = parking,
            WaitIds = position?.Fibers.Select(f => OrdinaryWait.Parse(f.Blocked?.ObligationId)).OfType<Guid>().ToArray(),
            Subscriptions = position is { ActivatingSubscriptions: true } ? position.Subscriptions : null,
            Owner = decision.Ordinary?.Dispatch.Grant ?? DurableInstanceOwner.For(instanceId)?.Grant,
            StreamId = new WorkflowStreamId(instanceId),
            ExpectedVersion = expectedVersion,
            Events = decision.Events,
            WaitContract = decision.Events.Any(e => e is WorkflowWaitRegisteredEvent) ? decision.WaitContract : null,
            Checkpoint = decision.Checkpoint,
            OwnerDeadline = position?.WorkflowDeadline ?? start?.WorkflowDeadline,
            // Only the matching compensation append can acknowledge a stopped reservation.
            OwnerCleanupPending = position is not null &&
                DurableScopedReservationRecovery.NeedsSettlement(decision.Checkpoint!, position) ? true : null,
            OwnerDecision = DurableInstanceOwner.For(instanceId)?.Decision,
            OwnerProtectedHead = RequiresProtectedPosition(position)
                ? ProtectedPosition.From(decision.Checkpoint!) : null,
            OwnerVerifiedSettlements = DurableInstanceOwner.For(instanceId)?.VerifiedSettlements,
            OwnerConfirmedTokens = position?.OwnedObligations
                .Where(o => o.LeasePhase == "Released" && o.AcceptedConfirmationId is not null)
                .Select(o => o.ProtectionToken!).ToArray(),
            OwnerSettlementIntents = position?.OwnedObligations.Where(o => o.Settlement is not null)
                .Select(o => o.Settlement!.IntentId).ToArray(),
            // Terminal checkpoint repair retains the historical blocked fibers,
            // but their completed workflow has no predecessor left to resume.
            OwnerAwaitingRelease = decision.Checkpoint is { } current && !DurableScopedReservationRecovery.IsTerminal(current) &&
                position?.Fibers.Any(f => f.Blocked?.Reason == DurableFiberBlockedReason.Predecessor) == true,
            OwnerFailureElected = position is not null && HasPendingFailure(position),
            OwnerCurrentAttempts = position is null ? null : Attempts(position),
            InboxOperations = CreateInboxOperations(inboxDelivery, decision),
            InboxRouteMutations = inboxDelivery?.Match?.RouteRevisions
                .Select(revision => new InboxRouteMutation(revision.Route, revision.Revision))
                .Concat(decision.InboxRouteMutations)
                .Distinct()
                .ToArray() ?? decision.InboxRouteMutations,
            InboxTargetPoisonOperations = CreatesTerminalState(decision.Events)
                ?
                [
                    new InboxTargetPoisonWrite(
                        instanceId,
                        DurableInboxPoisonCodes.TargetTerminal,
                        "The direct target became terminal before this accepted event matched a wait.")
                ]
                : [],
            OutboxRecords = CreateOutboxRecords(decision, aggregate, projectionOperations, expectedVersion, lifecycleContext)
                .Select(row => select && row.Kind == OutboxKinds.Continue
                    ? row with
                    {
                        WorkerInstanceId = instanceId.Value,
                        WorkerEnqueuedAt = decision.Events.LastOrDefault()?.OccurredAt ?? aggregate.UpdatedAt
                    } : row).ToArray(),
            ProjectionOperations = projectionOperations,
            StartIdempotencyOperations = CreateStartIdempotencyWrites(decision.Events),
            TimerSchedules = CreateTimerSchedules(decision.Events)
        };
    }

    private static bool CreatesTerminalState(IReadOnlyList<DurableWorkflowEvent> events) =>
        events.Any(workflowEvent => workflowEvent is
            WorkflowCompletedEvent or
            WorkflowTerminalEvent);

    internal ProviderCommitBatch CreateInboxOnlyBatch(
        InstanceId instanceId,
        StreamVersion expectedVersion,
        DurableInboxDelivery delivery,
        InboxRecordState state)
    {
        return new ProviderCommitBatch
        {
            Owner = DurableInstanceOwner.For(instanceId)?.Grant,
            StreamId = new WorkflowStreamId(instanceId),
            ExpectedVersion = expectedVersion,
            InboxOperations =
            [
                new InboxWrite(delivery.EventId, state)
                {
                    EnvelopeFingerprint = delivery.EnvelopeFingerprint,
                    Envelope = delivery.Envelope
                }
            ]
        };
    }

    private static IReadOnlyList<StartIdempotencyWrite> CreateStartIdempotencyWrites(IReadOnlyList<DurableWorkflowEvent> events)
    {
        return events
            .OfType<WorkflowStartedEvent>()
            .Where(started => !string.IsNullOrWhiteSpace(started.IdempotencyKey))
            .Select(started => new StartIdempotencyWrite(
                started.IdempotencyKey!,
                started.InstanceId,
                started.DefinitionId,
                started.DefinitionVersion,
                started.DefinitionFingerprint ?? throw new InvalidOperationException(
                    "An idempotent start must carry its definition fingerprint."),
                started.InputFingerprint ?? throw new InvalidOperationException(
                    "An idempotent start must carry its fixed-codec input fingerprint."))
            {
                InputSchemaDigest = started.InputSchemaDigest,
                ContractDigest = started.ContractDigest
            })
            .ToArray();
    }

    private static IReadOnlyList<OutboxWrite> CreateOutboxRecords(
        DurableDecision decision,
        DurableWorkflowAggregate aggregate,
        IReadOnlyList<ProjectionWrite> projectionOperations,
        StreamVersion expectedVersion,
        DurableLifecyclePublicationContext? lifecycleContext)
    {
        return decision.OutboxRecords
            .Concat(CreateContinuationOutboxRecords(decision, aggregate, projectionOperations))
            .Concat(DurableLifecycleOutbox.Create(expectedVersion, decision.Events, aggregate, projectionOperations, lifecycleContext))
            .ToArray();
    }

    /// <summary>
    /// DR-034: every commit that leaves the instance runnable carries an internal
    /// <c>continue</c> record inside the same commit boundary, so a host crash between commit
    /// and continuation never strands the instance. Runnability is judged from the committed
    /// facts: the projected status, an unblocking event in the batch (a wait matched or timer
    /// fired can leave the status Waiting while the unblocked branch is runnable), or a
    /// runnable cursor in the committed position envelope (a branch can suspend while a
    /// sibling still has work). Over-emission is harmless — a stale claim reloads the
    /// committed position and no-ops (DR-034 idempotence); under-emission strands.
    /// </summary>
    private static IReadOnlyList<OutboxWrite> CreateContinuationOutboxRecords(
        DurableDecision decision,
        DurableWorkflowAggregate aggregate,
        IReadOnlyList<ProjectionWrite> projectionOperations)
    {
        if (decision.Events.Count == 0 && !HasRunnableEnvelopeWork(decision.Checkpoint))
        {
            return [];
        }

        var status = projectionOperations
            .Select(write => write.InstanceSnapshot?.Status)
            .FirstOrDefault(candidate => candidate is not null)
            ?? aggregate.Snapshot.Status;
        var parkTransition = decision.Events.LastOrDefault(workflowEvent =>
            workflowEvent is WorkflowParkedEvent or WorkflowUnparkedEvent);
        var isParked = parkTransition is WorkflowParkedEvent ||
            (parkTransition is null && aggregate.ParkReason is not null);
        if (status is null
            or WorkflowStatus.Completed
            or WorkflowStatus.Failed
            or WorkflowStatus.Cancelled
            or WorkflowStatus.Terminated
            or WorkflowStatus.TimedOut ||
            isParked)
        {
            return [];
        }

        if (status is not (WorkflowStatus.Running or WorkflowStatus.CancellationRequested)
            && !decision.Events.Any(IsUnblockingEvent)
            // A scoped queue result still has one PendingCommit checkpoint to
            // finalize. The subsequent Queued checkpoint emits no such wake.
            && !(decision.HasScopedReservation && decision.Events.Any(e => e is WorkflowResourcePoolQueuedEvent))
            && !HasRunnableEnvelopeWork(decision.Checkpoint))
        {
            return [];
        }

        var lastEvent = decision.Events.LastOrDefault();
        var failedAttempt = decision.Events.OfType<WorkflowContinuationAttemptFailedEvent>().LastOrDefault();
        var signal = new DurableContinuationSignal
        {
            InstanceId = lastEvent?.InstanceId ?? decision.Checkpoint!.InstanceId,
            OccurredAt = lastEvent?.OccurredAt ?? aggregate.UpdatedAt ?? DateTimeOffset.UnixEpoch,
            NotBefore = failedAttempt?.NextEligibleAt
        };
        return [new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, signal.Serialize())
        {
            RetryNotBefore = signal.NotBefore
        }];
    }

    private static bool IsUnblockingEvent(DurableWorkflowEvent workflowEvent)
    {
        return workflowEvent
            is WorkflowWaitMatchedEvent
            or WorkflowTimerFiredEvent
            or WorkflowUnparkedEvent
            or WorkflowResourcePoolAcquiredEvent;
    }

    private static bool HasRunnableEnvelopeWork(CheckpointWrite? checkpoint)
    {
        if (checkpoint is null)
        {
            return false;
        }

        try
        {
            if (checkpoint.ContentType == DurableExecutionEnvelopeV2.ContentType)
            {
                var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
                // BeginSettlement blocks the fiber. The next visit still has to
                // reconcile the committed disposition before scheduling any fiber.
                if (envelope.OwnedObligations.Any(lease => lease.Settlement is not null)) return true;
                var runnable = envelope.Fibers
                    .Where(fiber => fiber.Phase == DurableFiberPhase.Runnable)
                    .Select(fiber => fiber.FiberId)
                    .ToHashSet(StringComparer.Ordinal);
                return envelope.Scheduler.NextFiberId is { } next && runnable.Contains(next);
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IReadOnlyList<TimerScheduleRequest> CreateTimerSchedules(IReadOnlyList<DurableWorkflowEvent> events)
    {
        return events
            .OfType<WorkflowTimerScheduledEvent>()
            .Select(timer => new TimerScheduleRequest
            {
                TimerId = timer.TimerId,
                InstanceId = timer.InstanceId,
                CommandId = new CommandId(timer.TimerId.Value),
                FireAt = timer.FireAt,
                WakeupName = timer.WakeupName
            })
            .ToArray();
    }

    private static IReadOnlyList<InboxWrite> CreateInboxOperations(
        DurableInboxDelivery? inboxDelivery,
        DurableDecision decision)
    {
        return inboxDelivery is { Match: not null } delivery
            ?
            [
                new InboxWrite(delivery.EventId, InboxRecordState.Applied)
                {
                    ExpectedState = InboxRecordState.Received,
                    MatchedWaitId = decision.Events.OfType<WorkflowWaitMatchedEvent>().FirstOrDefault()?.WaitId,
                    MatchedWaitSequence = decision.Events.OfType<WorkflowWaitMatchedEvent>().FirstOrDefault()?.WaitSequence,
                    Generation = delivery.Match.PendingEvent?.Generation ?? 0,
                    ExpectedDeliveryRevision = delivery.Match.PendingEvent?.Revision,
                    TargetInstanceId = delivery.TargetInstanceId
                },
                .. decision.InboxOperations
            ]
            : inboxDelivery is { } legacyDelivery
            ?
            [
                new InboxWrite(legacyDelivery.EventId, InboxRecordState.Applied)
                {
                    EnvelopeFingerprint = legacyDelivery.EnvelopeFingerprint,
                    Envelope = legacyDelivery.Envelope
                },
                .. decision.InboxOperations
            ]
            : decision.InboxOperations;
    }

}
