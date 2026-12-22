using System.Diagnostics;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private static EventEnvelope? ReadResumedEvent(
        WorkflowContractSet? contracts,
        CompiledWorkflowPlan plan,
        FiberRecord fiber,
        IReadOnlyList<DurableOwnedObligationState> ownedObligations,
        IReadOnlyList<DurablePendingResume> pendingResumes,
        out WaitId? consumedWaitId)
    {
        consumedWaitId = null;
        if (fiber.ResumeFromWaitId is not { } waitId) return null;
        if (pendingResumes.SingleOrDefault(item => item.WaitId.ToString() == waitId) is not { } pending)
        {
            if (contracts is not null) throw new InvalidDataException("A selected resume has no pending event.");
            return null;
        }

        consumedWaitId = pending.WaitId;
        var obligation = ownedObligations.SingleOrDefault(candidate => candidate.ObligationId == waitId);
        if (obligation is not null && obligation.FiberId != fiber.Id.Value)
            throw new InvalidOperationException($"Pending resume '{pending.WaitId}' is owned by a different fiber.");
        var payloadTypeBinding = obligation?.PayloadTypeBinding;
        var instruction = obligation?.InstructionId is { } instructionId
            ? plan.GetInstruction(new InstructionId(instructionId))
            : null;
        var authoredContract = instruction?.EventContract;
        if (contracts is not null && (pending.EventName is null || pending.EventContractVersion is null))
            throw new InvalidDataException("A selected resume has no exact event identity.");
        var eventName = EventName.Create(pending.EventName ?? "(unnamed)");
        var eventVersion = new EventContractVersion(pending.EventContractVersion ?? 1);
        if (instruction?.Subscription is { } subscription)
        {
            if (obligation?.SubscriptionBindingDigest != subscription.BindingDigest)
                throw new InvalidDataException("The pending subscription changed.");
            authoredContract = subscription.Contracts.SingleOrDefault(m =>
                m.EventName.Equals(eventName) && m.Version.Equals(eventVersion))
                ?? throw new InvalidDataException("The pending event is outside the declared family.");
            payloadTypeBinding = global::OrcaCore.Internal.ResumedPayloadBinding.For(authoredContract);
            if (pending.SelectedMember is not { } selected ||
                selected.EventName != eventName.Value || selected.Version != eventVersion.Value ||
                selected.Nominal != payloadTypeBinding ||
                selected.WireDigest != WorkflowWireSchema.Digest(authoredContract.BoundPayloadType) ||
                pending.Payload is not { Length: > 0 } ||
                pending.PayloadContentType != JsonWorkflowPayloadSerializer.JsonContentType)
                throw new InvalidDataException("The retained member does not prove the selected subscription payload.");
        }
        if (authoredContract is not null &&
            (!authoredContract.EventName.Equals(eventName) || !authoredContract.Version.Equals(eventVersion)))
        {
            throw new InvalidOperationException(
                $"Pending resume '{pending.WaitId}' does not match its authored event contract.");
        }

        if (contracts is not null &&
            (obligation is not { Kind: DurableOwnedObligationKind.PendingResume } ||
             obligation.FiberId != pending.FiberId?.Value || obligation.ScopeId != pending.ScopeId?.Value ||
             obligation.RegistrationSequence != pending.WaitSequence ||
             (obligation.PayloadSchemaDigest is not null && (pending.Payload is not { Length: > 0 } ||
                 pending.PayloadContentType != JsonWorkflowPayloadSerializer.JsonContentType)) ||
             !DurableWaitPayloadProof.CanResume(contracts, obligation, instruction, eventName.Value, eventVersion.Value)))
            throw new InvalidOperationException("No matching reader for the persisted wait proof.");

        return StepContextContracts.CreateResumedEvent(
            pending.MatchedEventId,
            authoredContract ?? WorkflowEventContract.Create(eventName, eventVersion),
            pending.CorrelationId ?? CorrelationId.Create("(uncorrelated)"),
            pending.OriginalOccurredAt ?? pending.MatchedAt,
            pending.Payload ?? [],
            pending.OriginalCausationEventId,
            global::OrcaCore.Internal.ResumedPayloadBinding.Resolve(payloadTypeBinding, authoredContract),
            obligation?.PayloadSchemaDigest ?? (authoredContract?.BoundPayloadType is { } type
                ? WorkflowWireSchema.Digest(type) : null), instruction?.Subscription?.BindingDigest);
    }

    private static FiberRecord ClearResume(FiberRecord fiber)
    {
        return fiber with { ResumeFromWaitId = null };
    }

    private static FiberRecord ClearStepPolicyState(FiberRecord fiber)
    {
        return fiber with
        {
            RetryAttempt = 0,
            RetryNotBefore = null,
            LogicalOperationKey = null,
            AttemptInFlight = false,
            TimeoutDeadline = null
        };
    }

    private static string LogicalOperationKey(
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction)
    {
        return $"{execution.ContinueAsNewGeneration}:{fiber.Id.Value}:{instruction.Id.Value}:{fiber.LoopIteration}";
    }

    private static IReadOnlyList<WaitId> ConsumedWaitIds(WaitId? waitId)
    {
        return waitId is { } consumed ? [consumed] : [];
    }

    private static bool IsRetryEligible(OrcaCoreException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error is WorkflowDefinitionException or
            WorkflowDeadlineExceededException or
            WorkflowWaitTimeoutException)
        {
            return false;
        }

        return !error.Code.StartsWith("SFE-AUTH-", StringComparison.Ordinal) &&
            !error.Code.StartsWith("SFE-TYPE-", StringComparison.Ordinal) &&
            !error.Code.StartsWith("WF-CANCEL", StringComparison.Ordinal) &&
            !error.Code.StartsWith("LEASE-", StringComparison.Ordinal);
    }

    private static void RemoveConsumedObligation(
        IList<DurableOwnedObligationState> ownedObligations,
        WaitId? waitId)
    {
        if (waitId is not { } consumed)
        {
            return;
        }

        var obligation = ownedObligations.FirstOrDefault(candidate =>
            candidate.ObligationId == consumed.ToString());
        // A scoped grant reuses the lexical obligation ID for its wake. Consuming that
        // wait leaves the resource obligation alive through the protected scope.
        if (obligation is not null &&
            !(obligation.Kind == DurableOwnedObligationKind.Resource && obligation.ProtectionToken is not null))
        {
            ownedObligations.Remove(obligation);
        }
    }

    private static long AllocateRegistrationSequence(ref StructuredExecutionState execution)
    {
        var allocated = execution.NextRegistrationSequence;
        execution = execution with
        {
            NextRegistrationSequence = checked(allocated + 1)
        };
        return allocated;
    }

    private static TerminalFiberCleanup RemoveTerminalFiberObligations(
        StructuredExecutionState execution,
        IList<DurableOwnedObligationState> ownedObligations,
        DateTimeOffset occurredAt)
    {
        var terminalFiberIds = execution.Fibers.Values
            .Where(fiber => fiber.Phase is FiberPhase.Completed or FiberPhase.Failed or FiberPhase.Cancelled)
            .Select(fiber => fiber.Id)
            .ToHashSet();
        foreach (var obligation in ownedObligations.Where(row =>
                     terminalFiberIds.Contains(new FiberId(row.FiberId)) &&
                     row.Kind == DurableOwnedObligationKind.Resource &&
                     row.LeasePhase == nameof(DurableLeaseObligationPhase.AmbiguousHeld)).ToArray())
            ownedObligations[ownedObligations.IndexOf(obligation)] = obligation with
            { LeasePhase = nameof(DurableLeaseObligationPhase.Quarantined), LeaseQuarantinedAt = occurredAt };
        var cancelled = ownedObligations
            .Where(obligation =>
                terminalFiberIds.Contains(new FiberId(obligation.FiberId)) &&
                !(obligation.Kind == DurableOwnedObligationKind.Resource &&
                  obligation.LeasePhase is
                      nameof(DurableLeaseObligationPhase.Queued) or nameof(DurableLeaseObligationPhase.PendingCommit) or
                      nameof(DurableLeaseObligationPhase.CancelledBeforeGrant) or nameof(DurableLeaseObligationPhase.Quarantined) or
                      nameof(DurableLeaseObligationPhase.Released) or
                      nameof(DurableLeaseObligationPhase.LeaseLost)))
            .ToArray();
        foreach (var obligation in cancelled)
        {
            ownedObligations.Remove(obligation);
        }

        return new TerminalFiberCleanup(
            cancelled
                .Where(obligation => obligation.Kind == DurableOwnedObligationKind.Wait)
                .Select(obligation => WaitId.Parse(obligation.ObligationId))
                .ToArray(),
            cancelled
                .Where(obligation => obligation.Kind == DurableOwnedObligationKind.Timer)
                .Select(obligation => new TimerId(Guid.Parse(obligation.ObligationId)))
                .ToArray(),
            terminalFiberIds.ToArray());
    }

    private sealed record TerminalFiberCleanup(
        IReadOnlyList<WaitId> WaitIds,
        IReadOnlyList<TimerId> TimerIds,
        IReadOnlyList<FiberId> TerminalFiberIds);

    private static bool BudgetReached(
        DurableDriverContext context,
        int commands,
        Stopwatch elapsed)
    {
        return (context.SingleCommand && commands > 0) || commands >= context.Budget.MaxCommandsPerSegment ||
            elapsed.Elapsed >= context.Budget.MaxSegmentDuration;
    }

    private static DurableSegmentResult Conflict(DurableCommandResult result)
    {
        return new DurableSegmentResult(
            DurableSegmentOutcome.Conflict,
            result.Message ?? $"Kernel command outcome {result.Outcome}.");
    }

    private static Task<DurableWorkflowAggregate> ReloadAggregateAsync(
        DurableDriverContext context,
        CancellationToken cancellationToken)
    {
        return new DurableAggregateLoader(context.Processor.EventStore)
            .LoadAsync(context.InstanceId, cancellationToken);
    }

    private static async Task<DurableSegmentResult> ParkAsync(
        DurableDriverContext context,
        DurableParkReason reason,
        string diagnostic,
        CancellationToken cancellationToken,
        StreamVersion? position = null)
    {
        var version = position ?? context.Aggregate.StreamVersion;
        var result = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableParkCommand(
                CommandId.New(),
                context.InstanceId,
                context.TimeProvider.GetUtcNow(),
                reason,
                diagnostic,
                FailedAttemptCount: 1,
                version)
            {
                ExpectedStreamVersion = version
            },
            cancellationToken)).ConfigureAwait(false);
        return result.Outcome == DurableCommandOutcome.Committed
            ? new DurableSegmentResult(DurableSegmentOutcome.Parked, diagnostic)
            : Conflict(result);
    }
}
