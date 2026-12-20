using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private async Task<DurableSegmentResult> FinishLeaseFailureAsync(
        DurableDriverContext context,
        StructuredExecutionState execution,
        FiberRecord returned,
        TState state,
        List<DurableOwnedObligationState> obligations,
        StreamVersion version,
        CancellationToken cancellationToken)
    {
        var instruction = plan.GetInstruction(returned.InstructionId);
        var lease = FindActiveScopedLease(returned, obligations);
        if (lease is not { LeasePhase: "Held" or "ReviewMarked", HolderKey: not null, ProtectionToken: not null } ||
            returned.AttemptInFlight || returned.Failure is not { } failure || returned.RetryAttempt < 1 ||
            returned.LogicalOperationKey != LogicalOperationKey(execution, returned, instruction) ||
            instruction.Kind != CompiledInstructionKind.Step || !HasRequiredLease(instruction, returned, obligations))
            return await ParkAsync(context, DurableParkReason.Poison, "Invalid protected failure position.",
                cancellationToken, version).ConfigureAwait(false);

        var aggregate = await ReloadAggregateAsync(context, cancellationToken).ConfigureAwait(false);
        if (aggregate.StreamVersion != version)
            return new DurableSegmentResult(DurableSegmentOutcome.Conflict, "Protected failure position advanced.");
        var grant = CommittedLeaseTickets(aggregate, lease.HolderKey);
        if (!DurableLeaseGrantAuthority.IsCompleteGroup(context.InstanceId, lease, grant))
            return await ParkAsync(context, DurableParkReason.Poison, "Incomplete protected failure grant.",
                cancellationToken, version).ConfigureAwait(false);

        // Closing an exact token is idempotent. After a crash between the
        // governance and terminal writes the receipt must still match the
        // original workflow grant before this occurrence can progress.
        var released = lease with { LeasePhase = nameof(DurableLeaseObligationPhase.Released) };
        await context.Processor.RecoverCommittedScopeExitsAsync(context.InstanceId, [released],
            context.TimeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        var evidence = await context.Processor.GetResourceReleaseEvidenceAsync(
            LeaseProtectionToken.Parse(lease.ProtectionToken), cancellationToken).ConfigureAwait(false);
        if (!evidence.HasValue || evidence.Value.ConfirmationId is not null ||
            !DurableResourceLeaseRecovery.MatchesRelease(context.InstanceId, lease, grant, evidence.Value))
            return await ParkAsync(context, DurableParkReason.Poison, "Protected failure has no matching release receipt.",
                cancellationToken, version).ConfigureAwait(false);

        obligations[obligations.IndexOf(lease)] = released with
        {
            LeaseTickets = DurableLeaseGrantAuthority.Retain(evidence.Value.ReleasedTickets)
        };
        execution = FailFiberAndAncestors(execution, returned, failure);
        var now = context.TimeProvider.GetUtcNow();
        var cleanup = RemoveTerminalFiberObligations(execution, obligations, now);
        var summary = failure.Code == "WF-LEGACY-LIFECYCLE" && failure.Message.IndexOf(": ", StringComparison.Ordinal) is > 0 and var split
            ? $"WF-STEP-UNHANDLED: {failure.Message[(split + 2)..]}"
            : $"{failure.Code}: {failure.Message}";
        var result = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableStepFailedCommand(CommandId.New(), context.InstanceId, now, instruction.Path, summary,
                BuildEnvelope(context, execution, state, obligations))
            {
                ExpectedStreamVersion = version,
                CancelWaitIds = cleanup.WaitIds,
                CancelTimerIds = cleanup.TimerIds,
                TerminalFiberIds = cleanup.TerminalFiberIds,
                StepOperationId = StepOperationId.Parse(returned.LogicalOperationKey),
                StepAttemptNumber = returned.RetryAttempt
            }, cancellationToken)).ConfigureAwait(false);
        return result.Outcome == DurableCommandOutcome.Committed ? DurableSegmentResult.Terminal : Conflict(result);
    }
}
