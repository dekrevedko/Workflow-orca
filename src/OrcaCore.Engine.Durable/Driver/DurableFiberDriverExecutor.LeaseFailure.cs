using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private static string FailureSummary(FiberFailure failure) =>
        failure.Code == "WF-LEGACY-LIFECYCLE" && failure.Message.IndexOf(": ", StringComparison.Ordinal) is > 0 and var split
            ? $"WF-STEP-UNHANDLED: {failure.Message[(split + 2)..]}"
            : $"{failure.Code}: {failure.Message}";

    private static bool NeedsQuarantine(DurableOwnedObligationState lease) =>
        lease.LeasePhase == nameof(DurableLeaseObligationPhase.AmbiguousHeld) ||
        lease.ProtectedEffects is { PendingExternalWork.Length: > 0 };

    private static void Detach(List<DurableOwnedObligationState> leases,
        DurableOwnedObligationState lease, DateTimeOffset now) =>
        leases[leases.IndexOf(lease)] = lease with
        {
            LeasePhase = nameof(DurableLeaseObligationPhase.Quarantined),
            LeaseQuarantinedAt = now,
            DependentFiberId = lease.FiberId,
            DependentScopeId = lease.ScopeId
        };

    // The position, outcome and full original grant are committed together. The
    // blocked fiber retains its item slot but relinquishes its runnable path.
    private async Task<DurableSegmentResult> BeginSettlementAsync(
        DurableDriverContext context, StructuredExecutionState execution, FiberRecord fiber, TState state,
        List<DurableOwnedObligationState> leases, DurableOwnedObligationState lease, StreamVersion version,
        WaitId? consumed, FiberFailure? failure, StepOperationId? operation, int? attempt, CancellationToken token)
    {
        var grant = DurableInstanceOwner.For(context.InstanceId)?.Grant;
        var now = await DecisionTimeAsync(context, token).ConfigureAwait(false);
        var intent = new DurableLeaseSettlement
        {
            IntentId = Guid.CreateVersion7(),
            Store = grant?.Store ?? Guid.Empty,
            Generation = execution.ContinueAsNewGeneration,
            Purpose = "Close",
            Position = version.Value,
            ControlRevision = grant?.ControlRevision ?? 0,
            ElectedAt = now,
            Instruction = fiber.InstructionId.Value,
            Operation = operation?.ToString(),
            Attempt = attempt
        };
        leases[leases.IndexOf(lease)] = lease with { Settlement = intent };
        var returned = ClearResume(fiber) with { Failure = failure, AttemptInFlight = false };
        var blocked = FiberReducer.Block(returned, FiberBlockedReason.Settlement, lease.ObligationId);
        execution = execution with
        {
            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers) { [fiber.Id] = blocked },
            Scheduler = FiberScheduler.RemoveRunnable(execution.Scheduler, [fiber.Id])
        };
        RemoveConsumedObligation(leases, consumed);
        var result = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableYieldCommand(CommandId.New(), context.InstanceId, now,
                $"{lease.AuthoredPath}:settlement", BuildEnvelope(context, execution, state, leases))
            {
                ExpectedStreamVersion = version,
                ConsumedResumeWaitIds = ConsumedWaitIds(consumed)
            }, token)).ConfigureAwait(false);
        return result.Outcome == DurableCommandOutcome.Committed ? DurableSegmentResult.Yielded : Conflict(result);
    }

    private async Task<DurableSegmentResult?> RecoverSettlementsAsync(
        DurableDriverContext context, StructuredExecutionState execution, TState state,
        List<DurableOwnedObligationState> leases, StreamVersion version, CancellationToken token)
    {
        if (context.FiberEnvelope?.PendingRegistrationFailure is { } rejection)
            return await CompleteRegistrationFailureAsync(context, context.FiberEnvelope, version, rejection, token)
                .ConfigureAwait(false);
        foreach (var lease in leases.Where(o => o.Settlement is not null))
        {
            var intent = lease.Settlement!;
            var tickets = CommittedLeaseTickets(context.Aggregate, lease.HolderKey!);
            execution.Fibers.TryGetValue(new FiberId(lease.FiberId), out var fiber);
            var valid = intent.Generation == execution.ContinueAsNewGeneration &&
                fiber?.Blocked is { Reason: FiberBlockedReason.Settlement } block &&
                block.ObligationId == lease.ObligationId && fiber.InstructionId.Value == intent.Instruction &&
                fiber.OwningScopeId?.Value == lease.ScopeId;
            var evidence = await context.Processor.CheckDispositionAsync(context.InstanceId, lease,
                tickets, version, valid, token).ConfigureAwait(false);
            if (evidence is null || fiber is null) continue;
            var resumed = FiberReducer.Resume(fiber);
            execution = ResumeDisposition(execution, resumed);
            leases[leases.IndexOf(lease)] = lease with
            {
                LeasePhase = nameof(DurableLeaseObligationPhase.Released),
                LeaseTickets = DurableLeaseGrantAuthority.Retain(evidence.ReleasedTickets),
                Settlement = null
            };
            if (resumed.Failure is { } failure)
                return await PublishFailureAsync(context, execution, resumed, plan.GetInstruction(resumed.InstructionId),
                    state, leases, version, null, failure,
                    intent.Operation is null ? null : StepOperationId.Parse(intent.Operation),
                    intent.Attempt, false, token).ConfigureAwait(false);
            return await PublishLeaseExitAsync(context, execution, resumed, state, leases, lease, version, token)
                .ConfigureAwait(false);
        }
        return DurableCommitMaterializer.HasPendingFailure(context.FiberEnvelope!)
            ? DurableSegmentResult.Suspended : null;
    }

    private StructuredExecutionState ResumeDisposition(StructuredExecutionState execution, FiberRecord resumed) =>
        execution with
        {
            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers) { [resumed.Id] = resumed },
            Scheduler = FiberScheduler.Create(new[] { resumed.Id }.Concat(execution.Scheduler.RunnableFiberIds)
                .Distinct().Take(maxConcurrentExecutionPathsPerInstance).ToArray())
        };

    private async Task<DurableSegmentResult> PublishLeaseExitAsync(
        DurableDriverContext context, StructuredExecutionState execution, FiberRecord fiber, TState state,
        List<DurableOwnedObligationState> leases, DurableOwnedObligationState lease,
        StreamVersion version, CancellationToken token)
    {
        var instruction = plan.GetInstruction(fiber.InstructionId);
        execution = fiber.ResultPayload is not null && fiber.OwningScopeId is not null
            ? ReturnBranch(execution, fiber).State
            : MoveTo(execution, fiber, RequiredNext(instruction));
        var now = context.TimeProvider.GetUtcNow();
        if (NeedsQuarantine(lease)) Detach(leases, lease, now);
        var cleanup = RemoveTerminalFiberObligations(execution, leases, now);
        var result = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableStepCompletedCommand(CommandId.New(), context.InstanceId, now, instruction.Path,
                BuildEnvelope(context, execution, state, leases))
            {
                ExpectedStreamVersion = version,
                ReleaseResourceHolderKeys = NeedsQuarantine(lease) ? [] : [lease.HolderKey!],
                CancelWaitIds = cleanup.WaitIds,
                CancelTimerIds = cleanup.TimerIds,
                TerminalFiberIds = cleanup.TerminalFiberIds
            }, token)).ConfigureAwait(false);
        return result.Outcome == DurableCommandOutcome.Committed ? DurableSegmentResult.Yielded : Conflict(result);
    }
}
