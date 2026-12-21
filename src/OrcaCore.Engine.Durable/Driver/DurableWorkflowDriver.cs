using System.Diagnostics;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

using WorkflowStatus = global::OrcaCore.WorkflowInstanceStatus;

/// <summary>
/// Drives one instance's advancement segments through the interpreter (DR-001 host side,
/// in-process form). Loads committed facts and the persisted envelope, binds the definition
/// version recorded at start (DR-016), and runs segments until the instance suspends, ends,
/// or parks. Restart-safe scheduling (continuation pump) arrives with DR-P2; the facade
/// invokes this driver on every local trigger.
/// </summary>
internal sealed class DurableWorkflowDriver(
    DurableCommandProcessor processor,
    DurableDriverCatalog catalog,
    JsonWorkflowPayloadSerializer serializer,
    TimeProvider timeProvider,
    DurableDriverBudget? budget = null,
    IDurableDriverObserver? observer = null,
    DurableResourceLeaseRecovery? recovery = null)
{
    private readonly DurableDriverBudget budget = budget ?? DurableDriverBudget.Default;
    private readonly DurableAggregateLoader aggregateLoader = new(processor.EventStore);
    private readonly IDurableDriverObserver observer = observer ?? NullDurableDriverObserver.Instance;

    internal Task<DurableSegmentResult> DriveAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        return DriveAsync(instanceId, DurableDriveMode.Opportunistic, cancellationToken);
    }

    internal Task<DurableSegmentResult> DriveAsync(
        InstanceId instanceId,
        DurableDriveMode mode,
        CancellationToken cancellationToken) =>
        DriveVisitAsync(instanceId, mode, failureCursor: null, default, cancellationToken,
            followAdmissions: mode == DurableDriveMode.Opportunistic);

    internal async Task<DurableSegmentResult> DriveVisitAsync(
        InstanceId instanceId,
        DurableDriveMode mode,
        DurableDriveFailureCursor? failureCursor,
        CancellationToken admissionToken,
        CancellationToken cancellationToken,
        bool followAdmissions = true)
    {
        var visit = new DurableDriveVisit(mode, followAdmissions, admissionToken);
        async Task<DurableSegmentResult> AdvanceAsync()
        {
            var outcome = await DriveOwnedAsync(instanceId, mode, visit, failureCursor ?? new(), admissionToken,
                cancellationToken).ConfigureAwait(false);
            return visit.StartRejection is { } rejection ? outcome with { StartRejection = rejection } : outcome;
        }

        if (processor.Runtime.Authority is null)
            return await AdvanceAsync().ConfigureAwait(false);

        await using var owner = await DurableInstanceOwner.TryTakeAsync(processor.Runtime,
            instanceId, InstanceControl.None, cancellationToken, driving: true).ConfigureAwait(false);
        if (owner is null)
            return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                "A live activation owns the workflow.", CommittedProgress: false);
        owner.Retry = true;
        var result = await DurableInstanceOwner.WithinAsync(owner, async () =>
        {
            // A successful confirmation can outlive its caller and the workflow.
            // The indexed wake is independent of business capability and terminal status.
            // A pending stop excludes a checkpoint-only tombstone. Let it win,
            // leaving the independent confirmation wake for the terminal turn.
            if (owner.Grant.Control == InstanceControl.None && owner.HasPendingConfirmations && recovery is not null)
                await recovery.ReconcileReleaseGapsAsync(instanceId, cancellationToken).ConfigureAwait(false);

            // Reconstruct a stop whose registering worker died before the workflow append.
            if (owner.Grant.Control != InstanceControl.None)
            {
                var now = await processor.Runtime.Authority.UtcNowAsync(cancellationToken).ConfigureAwait(false);
                var stop = owner.Grant.Control == InstanceControl.Deadline
                    ? await processor.ExpireWorkflowAsync(instanceId, now, cancellationToken).ConfigureAwait(false)
                    : owner.Grant.Control == InstanceControl.Termination
                    ? await processor.ProcessAsync(new TerminateWorkflowCommand
                        { CommandId = CommandId.New(), InstanceId = instanceId, RequestedAt = now }, cancellationToken).ConfigureAwait(false)
                    : await processor.ProcessAsync(new CancelWorkflowCommand
                        { CommandId = CommandId.New(), InstanceId = instanceId, RequestedAt = now }, cancellationToken).ConfigureAwait(false);
                if (stop.Outcome == DurableCommandOutcome.Conflict)
                    return new DurableSegmentResult(DurableSegmentOutcome.Conflict, stop.Message);
            }
            return await AdvanceAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
        owner.Retry = result.Outcome == DurableSegmentOutcome.Conflict ||
            result.Outcome == DurableSegmentOutcome.BudgetExhausted && !result.CommittedProgress;
        return result;
    }

    private async Task<DurableSegmentResult> DriveOwnedAsync(InstanceId instanceId, DurableDriveMode mode,
        DurableDriveVisit visit, DurableDriveFailureCursor failureCursor, CancellationToken admissionToken,
        CancellationToken cancellationToken)
    {
        DurableLoadedExecutionState? previousUnreconciled = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (DurableInstanceOwner.For(instanceId)?.Retired == true)
                return new DurableSegmentResult(DurableSegmentOutcome.Conflict, "Owner retired.");
            var loaded = await aggregateLoader.LoadExecutionStateAsync(instanceId, cancellationToken).ConfigureAwait(false);
            var checkpointOption = loaded.Checkpoint;
            var aggregate = loaded.Aggregate;
            if (!loaded.NeedsPositionReload && DurableInstanceOwner.For(instanceId) is { } activationOwner &&
                !await activationOwner.VerifyInheritedPositionAsync(checkpointOption.HasValue ? checkpointOption.Value : null,
                    cancellationToken).ConfigureAwait(false))
                return DurableSegmentResult.Suspended;
            if (!loaded.NeedsPositionReload)
                failureCursor.Observe(aggregate.StreamVersion);
            if (aggregate.Status is null)
            {
                return new DurableSegmentResult(
                    DurableSegmentOutcome.Suspended,
                    "Instance has no committed start fact.");
            }

            if (aggregate.IsTerminal)
            {
                processor.Admissions.ObserveTerminal(instanceId);
                if (checkpointOption.HasValue)
                    await processor.SettleStoppedReservationsAsync(checkpointOption.Value, timeProvider.GetUtcNow(), cancellationToken)
                        .ConfigureAwait(false);
                return DurableSegmentResult.Terminal;
            }

            if (aggregate.Status == WorkflowStatus.CancellationRequested)
            {
                var deadline = checkpointOption.HasValue && checkpointOption.Value.ContentType == DurableExecutionEnvelopeV2.ContentType
                    ? DurableExecutionEnvelopeV2.Deserialize(checkpointOption.Value.Payload).WorkflowDeadline
                    : aggregate.StartWorkflowDeadline;
                var pending = await processor.HasRunningStepAsync(instanceId, cancellationToken).ConfigureAwait(false);
                var now = await processor.DecisionTimeAsync(timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                if (pending && !(deadline <= now))
                {
                    // The persisted request owns the logical race, but cooperative user code
                    // still has the physical step. Keep the continuation claim retryable.
                    return new DurableSegmentResult(
                        DurableSegmentOutcome.BudgetExhausted,
                        "Cooperative cancellation is waiting for an active step to return.",
                        CommittedProgress: false);
                }

                var cancelled = await processor.FinalizeCancellationAsync(
                    instanceId,
                    now,
                    cancellationToken,
                    physicalReturnPending: pending).ConfigureAwait(false);
                return cancelled.Outcome is DurableCommandOutcome.Committed or DurableCommandOutcome.NoOp
                    ? DurableSegmentResult.Terminal
                    : new DurableSegmentResult(
                        DurableSegmentOutcome.Conflict,
                        cancelled.Message ?? "Cancellation finalization conflicted.");
            }

            if (aggregate.ParkReason is not null)
            {
                return new DurableSegmentResult(DurableSegmentOutcome.Parked, aggregate.ErrorSummary);
            }

            if (loaded.NeedsPositionReload)
            {
                if (previousUnreconciled is not null && loaded.HasSameUnreconciledPositionAs(previousUnreconciled))
                {
                    var summary = $"Execution-position integrity failure: unchanged checkpoint and tail cannot reconcile " +
                        $"'{loaded.EventRequiringReload!.GetType().Name}' ({loaded.EventRequiringReload.EventId}) " +
                        $"at stream version {aggregate.StreamVersion}. No supported checkpoint repair exists; " +
                        "re-arming will park again. This indicates an engine or provider defect.";
                    var parked = await ParkAsync(instanceId, DurableParkReason.Poison, summary,
                        checkpointOption.HasValue ? checkpointOption.Value.StreamVersion : null,
                        aggregate.StreamVersion, cancellationToken).ConfigureAwait(false);
                    if (parked.Outcome == DurableCommandOutcome.Committed)
                        return new DurableSegmentResult(DurableSegmentOutcome.Parked, summary);
                    previousUnreconciled = null; // A concurrent commit invalidated this parking attempt.
                }
                else previousUnreconciled = loaded;
                var conflict = new DurableSegmentResult(DurableSegmentOutcome.Conflict,
                    "Execution position changed while loading its checkpoint and tail.");
                if (visit.TryContinue(conflict)) continue;
                return conflict;
            }
            previousUnreconciled = null;

            if (aggregate.ContinuationRetryNotBefore is { } notBefore &&
                notBefore > await processor.ContinuationTimeAsync(timeProvider, cancellationToken).ConfigureAwait(false))
            {
                // A competing host can record a failure after the pump's preliminary
                // check. Keep its wake retryable until this loaded backoff expires.
                return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                    "Continuation retry is not due yet.", CommittedProgress: false);
            }

            var executor = ResolveExecutor(aggregate, checkpointOption);
            if (executor is null)
            {
                // A worker without this exact version has no authority to consume its
                // continuation. Keep the claim retryable even before the first checkpoint.
                // A locally registered, incompatible fingerprint remains a binding failure.
                var driverOwned = aggregate.StartInputPayload is not null ||
                    (checkpointOption.HasValue && checkpointOption.Value.ContentType == DurableExecutionEnvelopeV2.ContentType);
                if (!driverOwned) return DurableSegmentResult.Suspended;
                // A full host may opportunistically match a direct event for a
                // version it cannot execute. Preserve recovery independently of
                // an older, still leased continuation from a dead process.
                if (mode == DurableDriveMode.Opportunistic)
                    return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                        "An eligible reader is required for this workflow.", CommittedProgress: false);
                if (aggregate.DefinitionId is { } id && aggregate.DefinitionVersion is { } version &&
                    catalog.Resolve(id, version) is null)
                    return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                        "This worker does not have the requested definition version.", CommittedProgress: false);

                await ParkVersionBindingAsync(aggregate, instanceId, checkpointOption, cancellationToken)
                    .ConfigureAwait(false);
                return new DurableSegmentResult(
                    DurableSegmentOutcome.Parked,
                    VersionBindingSummary(aggregate, checkpointOption));
            }

            DurableExecutionEnvelopeV2? fiberEnvelope = null;
            if (checkpointOption.HasValue)
            {
                var checkpoint = checkpointOption.Value;
                if (checkpoint.ContentType == DurableExecutionEnvelopeV2.ContentType)
                {
                    fiberEnvelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
                }
                else
                {
                    // DR-012/DR-AC-018: a checkpoint without a readable position envelope is
                    // never resumed under a guessed position.
                    var summary = $"Checkpoint content type '{checkpoint.ContentType}' does not carry a durable " +
                                  "execution-position envelope; reset the development instance or use operator " +
                                  "intervention. Automatic compatibility recovery is not supported.";
                    await ParkAsync(
                        instanceId,
                        DurableParkReason.RuntimeStateVersion,
                        summary,
                        checkpoint.StreamVersion,
                        aggregate.StreamVersion,
                        cancellationToken).ConfigureAwait(false);
                    return new DurableSegmentResult(DurableSegmentOutcome.Parked, summary);
                }
            }

            WorkerActivation? activation = null;
            if (processor.Definitions?.Capabilities is not null)
            {
                if (fiberEnvelope is not null)
                {
                    DurableWaitPayloadProof.ValidateSelectedEvents(fiberEnvelope, aggregate);
                    activation = WorkerActivation.From(fiberEnvelope);
                }
                else if (aggregate.DefinitionId is { } id && aggregate.DefinitionVersion is { } version &&
                    aggregate.StartPlanFingerprint is { } plan && aggregate.StartContractDigest is { } digest)
                {
                    activation = new(WorkerCapabilities.DefinitionKey(id.Value, version.Value),
                        WorkerCapabilities.ExecutionKey(id.Value, version.Value, plan, digest, aggregate.StartProtectedPolicyDigest), []);
                }
                if (activation is null)
                    throw new InvalidDataException("A durable execution is missing its activation binding.");
            }

            var context = new DurableDriverContext(
                instanceId,
                aggregate,
                fiberEnvelope,
                processor,
                serializer,
                timeProvider,
                visit.IsFollowUp || mode == DurableDriveMode.RequiredShared ? budget.ForSharedTurn() : budget,
                failureCursor)
            {
                Activation = activation, SingleCommand = visit.IsFollowUp, AdmissionToken = admissionToken,
                InitialInline = mode == DurableDriveMode.Opportunistic && !visit.IsFollowUp && fiberEnvelope is null
            };
            if (admissionToken.IsCancellationRequested)
                return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted, "Admission stopped.");
            var currentOwner = DurableInstanceOwner.For(instanceId);
            if (!context.CanEnter(currentOwner) && !context.CanSettle(currentOwner))
                return new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                    "A compatible worker is required for this activation.", CommittedProgress: false);

            var segmentElapsed = Stopwatch.StartNew();
            DurableSegmentResult result;
            try
            {
                result = await executor.RunSegmentAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (StructuredExecutionLimitException error) when (
                error.Code == StructuredExecutionLimitCodes.SerializedEnvelopeExceeded)
            {
                // The start already owns its key. Retrying an oversized checkpoint can
                // re-enter user work. Preserve the last successful checkpoint and park
                // only if the stream is still at this driver's last observed commit.
                var checkpoint = await processor.EventStore.LoadCheckpointAsync(instanceId, cancellationToken)
                    .ConfigureAwait(false);
                var parked = await ParkAsync(instanceId, DurableParkReason.Poison,
                    $"{error.Code}: {error.Message}", checkpoint.HasValue ? checkpoint.Value.StreamVersion : null,
                    failureCursor.ObservedThrough!.Value, cancellationToken).ConfigureAwait(false);
                result = parked.Outcome == DurableCommandOutcome.Committed
                    ? new DurableSegmentResult(DurableSegmentOutcome.Parked, error.Message)
                    : new DurableSegmentResult(DurableSegmentOutcome.Conflict, parked.Message);
            }
            segmentElapsed.Stop();
            // A committed policy boundary may also have used the last command or
            // exceeded the configured duration. Leave its successor for a fresh visit.
            var exhausted = context.CommittedCommands >= context.Budget.MaxCommandsPerSegment ||
                segmentElapsed.Elapsed >= context.Budget.MaxSegmentDuration;
            if (exhausted && result.Outcome is DurableSegmentOutcome.PolicyBoundary or DurableSegmentOutcome.Yielded
                    or DurableSegmentOutcome.ContinuedAsNew)
                result = result with { Outcome = DurableSegmentOutcome.BudgetExhausted, CommittedProgress = true };

            await ObserveSegmentAsync(aggregate, result, segmentElapsed.Elapsed, cancellationToken)
                .ConfigureAwait(false);
            // A failed append supplies no successor. Return the conflict unchanged so
            // the pump keeps the claim retryable, even when this segment ran long.
            if (visit.TryContinue(result, exhausted)) continue;
            if (result.Outcome == DurableSegmentOutcome.Terminal) processor.Admissions.ObserveTerminal(instanceId);
            return result;
        }
    }

    private async ValueTask ObserveSegmentAsync(
        DurableWorkflowAggregate aggregate,
        DurableSegmentResult result,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        if (aggregate.DefinitionId is not { } definitionId ||
            aggregate.DefinitionVersion is not { } definitionVersion)
        {
            return;
        }

        try
        {
            await observer
                .OnSegmentCompletedAsync(
                    new DurableDriverSegmentObservation(
                        definitionId,
                        definitionVersion,
                        result.Outcome.ToString(),
                        duration),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Driver observations are diagnostics and must not alter workflow outcomes.
        }
    }

    internal async Task<DurableCommandResult> RearmAsync(
        InstanceId instanceId,
        DurableRearmRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var aggregate = await aggregateLoader.LoadAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (aggregate.StreamVersion != request.ExpectedStreamVersion)
        {
            return new DurableCommandResult(
                DurableCommandOutcome.Conflict,
                $"Expected stream version {request.ExpectedStreamVersion}, but found {aggregate.StreamVersion}.",
                aggregate.StreamVersion);
        }

        if (aggregate.ParkReason is not { } reason)
        {
            return new DurableCommandResult(
                DurableCommandOutcome.NoOp,
                "Only a parked workflow instance can be re-armed.",
                aggregate.StreamVersion);
        }

        var preconditionFailure = await ValidateRearmPreconditionAsync(
            aggregate,
            reason,
            request,
            cancellationToken).ConfigureAwait(false);
        if (preconditionFailure is not null)
        {
            return new DurableCommandResult(
                DurableCommandOutcome.NoOp,
                preconditionFailure,
                aggregate.StreamVersion);
        }

        return await processor
            .ProcessAsync(
                new DurableUnparkCommand(
                    CommandId.New(),
                    instanceId,
                    timeProvider.GetUtcNow(),
                    request.ExpectedStreamVersion),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private IDurableDriverExecutor? ResolveExecutor(
        DurableWorkflowAggregate aggregate,
        Abstractions.Primitives.Option<CheckpointWrite> checkpoint)
    {
        var binding = checkpoint.HasValue &&
            checkpoint.Value.ContentType == DurableExecutionEnvelopeV2.ContentType
                ? DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload).PlanBinding
                : null;
        if (binding is not null && (binding.ContractDigest is null ||
            (aggregate.StartContractDigest is not null && (aggregate.StartContractDigest != binding.ContractDigest ||
                aggregate.StartProtectedPolicyDigest != binding.ProtectedPolicyDigest))))
            return null;
        if (binding is null && processor.Definitions?.Contracts is not null &&
            (aggregate.StartContractDigest is null || aggregate.StartPlanFingerprint is null ||
                aggregate.StartInputPayload is null || aggregate.StartInputContentType != JsonWorkflowPayloadSerializer.JsonContentType))
            return null;
        return aggregate.DefinitionId is { } definitionId && aggregate.DefinitionVersion is { } definitionVersion
            ? catalog.Resolve(definitionId, definitionVersion, binding?.PlanFingerprint ?? aggregate.StartPlanFingerprint,
                binding?.ContractDigest ?? aggregate.StartContractDigest)
            : null;
    }

    private async Task<string?> ValidateRearmPreconditionAsync(
        DurableWorkflowAggregate aggregate,
        DurableParkReason reason,
        DurableRearmRequest request,
        CancellationToken cancellationToken)
    {
        if (processor.Definitions?.Capabilities is { } capabilities)
        {
            var persisted = await processor.EventStore.LoadCheckpointAsync(aggregate.InstanceId, cancellationToken)
                .ConfigureAwait(false);
            if (persisted.HasValue && persisted.Value.ContentType == DurableExecutionEnvelopeV2.ContentType &&
                WorkerActivation.From(DurableExecutionEnvelopeV2.Deserialize(persisted.Value.Payload)) is { } activation &&
                !capabilities.CanExecute(activation))
                return "A compatible worker is required to re-arm this instance.";
        }
        switch (reason)
        {
            case DurableParkReason.VersionBinding:
            {
                var checkpoint = await processor.EventStore
                    .LoadCheckpointAsync(aggregate.InstanceId, cancellationToken)
                    .ConfigureAwait(false);
                return ResolveExecutor(aggregate, checkpoint) is null
                    ? "The definition version bound at start is still unavailable or incompatible."
                    : null;
            }
            case DurableParkReason.RuntimeStateVersion:
            {
                var checkpoint = await processor.EventStore
                    .LoadCheckpointAsync(aggregate.InstanceId, cancellationToken)
                    .ConfigureAwait(false);
                if (!checkpoint.HasValue ||
                    checkpoint.Value.ContentType != DurableExecutionEnvelopeV2.ContentType)
                {
                    return "The checkpoint has not been migrated to durable execution envelope format 2.";
                }

                try
                {
                    var version = DurableExecutionEnvelopeV2
                        .Deserialize(checkpoint.Value.Payload)
                        .EnvelopeVersion;
                    return version == DurableExecutionEnvelopeV2.CurrentVersion
                        ? null
                        : $"Checkpoint envelope version {version} is not supported.";
                }
                catch (Exception exception) when (exception is System.Text.Json.JsonException or NotSupportedException)
                {
                    return $"The migrated checkpoint envelope is not readable: {exception.Message}";
                }
            }
            case DurableParkReason.Poison:
                return request.AcknowledgePoison
                    ? null
                    : "Poison re-arm requires explicit operator acknowledgement.";
            default:
                return $"Park reason '{reason}' is not re-armable by this runtime.";
        }
    }

    private async Task ParkVersionBindingAsync(
        DurableWorkflowAggregate aggregate,
        InstanceId instanceId,
        Abstractions.Primitives.Option<CheckpointWrite> checkpointOption,
        CancellationToken cancellationToken)
    {
        await ParkAsync(
            instanceId,
            DurableParkReason.VersionBinding,
            VersionBindingSummary(aggregate, checkpointOption),
            checkpointOption.HasValue ? checkpointOption.Value.StreamVersion : null,
            aggregate.StreamVersion,
            cancellationToken).ConfigureAwait(false);
    }

    private static string VersionBindingSummary(
        DurableWorkflowAggregate aggregate,
        Abstractions.Primitives.Option<CheckpointWrite> checkpoint)
    {
        var fingerprint = checkpoint.HasValue &&
            checkpoint.Value.ContentType == DurableExecutionEnvelopeV2.ContentType
                ? DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload).PlanBinding.PlanFingerprint
                : null;
        return $"Definition '{aggregate.DefinitionId}' version '{aggregate.DefinitionVersion}'" +
            (fingerprint is null ? string.Empty : $" fingerprint '{fingerprint}'") +
            " bound at start is not registered on this host (DU-040); register the exact binding, " +
            "then explicitly re-arm the instance.";
    }

    private Task<DurableCommandResult> ParkAsync(
        InstanceId instanceId,
        DurableParkReason reason,
        string errorSummary,
        StreamVersion? positionStreamVersion,
        StreamVersion expectedStreamVersion,
        CancellationToken cancellationToken)
    {
        return processor
            .ProcessAsync(
                new DurableParkCommand(
                    CommandId.New(),
                    instanceId,
                    timeProvider.GetUtcNow(),
                    reason,
                    errorSummary,
                    FailedAttemptCount: 1,
                    positionStreamVersion)
                {
                    ExpectedStreamVersion = expectedStreamVersion
                },
                cancellationToken);
    }
}
