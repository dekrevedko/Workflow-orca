using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private async Task<BranchReturnCommit> CommitBranchReturnAsync(
        DurableDriverContext context,
        StructuredExecutionState execution,
        TState state,
        FiberRecord fiber,
        CompiledInstruction instruction,
        List<DurableOwnedObligationState> ownedObligations,
        WaitId? consumedWaitId,
        StreamVersion currentVersion,
        CancellationToken cancellationToken)
    {
        if (FindActiveScopedLease(fiber, ownedObligations) is not null &&
            instruction.NextInstructionId is { } releaseId)
        {
            byte[] resultPayload;
            try
            {
                resultPayload = await SelectAsync(context, execution,
                    () => ProjectBranchResultPayload(execution, fiber), cancellationToken).ConfigureAwait(false);
            }
            catch (StructuredExecutionLimitException exception)
            {
                var failure = await FailBranchReturnLimitAsync(context, execution, state, fiber, instruction,
                    ownedObligations, consumedWaitId, currentVersion, exception, cancellationToken).ConfigureAwait(false);
                return new BranchReturnCommit(execution, currentVersion, failure);
            }
            var stagedReturn = ClearResume(fiber) with
            {
                InstructionId = releaseId,
                ResultPayload = resultPayload
            };
            execution = execution with
            {
                Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                {
                    [fiber.Id] = stagedReturn
                },
                Scheduler = FiberScheduler.CompleteTurn(
                    execution.Scheduler,
                    fiber.Id,
                    requeueSelected: true)
            };
            RemoveConsumedObligation(ownedObligations, consumedWaitId);
            var staged = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                new DurableStepCompletedCommand(
                    CommandId.New(),
                    context.InstanceId,
                    context.TimeProvider.GetUtcNow(),
                    $"{instruction.Path}:branch-return-pending-release",
                    BuildEnvelope(context, execution, state, ownedObligations))
                {
                    ExpectedStreamVersion = currentVersion,
                    ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId)
                },
                cancellationToken)).ConfigureAwait(false);
            return staged.Outcome == DurableCommandOutcome.Committed
                ? new BranchReturnCommit(execution, staged.StreamVersion, null)
                : new BranchReturnCommit(execution, currentVersion, Conflict(staged));
        }

        var returningFibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
        {
            [fiber.Id] = ClearResume(fiber)
        };
        execution = execution with { Fibers = returningFibers };
        RemoveConsumedObligation(ownedObligations, consumedWaitId);
        try
        {
            execution = await SelectAsync(context, execution,
                () => ReturnBranch(execution, fiber).State, cancellationToken).ConfigureAwait(false);
        }
        catch (StructuredExecutionLimitException exception)
        {
            var terminal = await FailBranchReturnLimitAsync(
                context,
                execution,
                state,
                fiber,
                instruction,
                ownedObligations,
                consumedWaitId,
                currentVersion,
                exception,
                cancellationToken).ConfigureAwait(false);
            return new BranchReturnCommit(execution, currentVersion, terminal);
        }

        var occurredAt = context.TimeProvider.GetUtcNow();
        var cleanup = RemoveTerminalFiberObligations(execution, ownedObligations, occurredAt);
        var committed = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableStepCompletedCommand(
                CommandId.New(),
                context.InstanceId,
                occurredAt,
                $"{instruction.Path}:branch-return",
                BuildEnvelope(context, execution, state, ownedObligations))
            {
                ExpectedStreamVersion = currentVersion,
                ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),
                CancelWaitIds = cleanup.WaitIds,
                CancelTimerIds = cleanup.TimerIds,
                TerminalFiberIds = cleanup.TerminalFiberIds
            },
            cancellationToken)).ConfigureAwait(false);
        return committed.Outcome == DurableCommandOutcome.Committed
            ? new BranchReturnCommit(execution, committed.StreamVersion, null)
            : new BranchReturnCommit(execution, currentVersion, Conflict(committed));
    }

    private async Task<DurableSegmentResult> FailBranchReturnLimitAsync(
        DurableDriverContext context,
        StructuredExecutionState execution,
        TState state,
        FiberRecord fiber,
        CompiledInstruction instruction,
        List<DurableOwnedObligationState> ownedObligations,
        WaitId? consumedWaitId,
        StreamVersion currentVersion,
        StructuredExecutionLimitException exception,
        CancellationToken cancellationToken)
    {
        if (FindActiveScopedLease(fiber, ownedObligations) is not null)
            return await CommitInstructionFailureAsync(context, execution, fiber, instruction, state,
                ownedObligations, currentVersion, consumedWaitId, exception.Code, exception.Message,
                cancellationToken).ConfigureAwait(false);
        var failure = FailureProvenance.Create(
            plan,
            execution,
            fiber,
            instruction,
            exception.Code,
            exception.Message);
        execution = FailFiberAndAncestors(execution, fiber, failure);
        RemoveConsumedObligation(ownedObligations, consumedWaitId);
        var occurredAt = context.TimeProvider.GetUtcNow();
        var cleanup = RemoveTerminalFiberObligations(execution, ownedObligations, occurredAt);
        var failedReturn = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableStepFailedCommand(
                CommandId.New(),
                context.InstanceId,
                occurredAt,
                $"{instruction.Path}:branch-return",
                $"{failure.Code}: {failure.Message}",
                BuildEnvelope(context, execution, state, ownedObligations))
            {
                ExpectedStreamVersion = currentVersion,
                ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),
                CancelWaitIds = cleanup.WaitIds,
                CancelTimerIds = cleanup.TimerIds,
                TerminalFiberIds = cleanup.TerminalFiberIds
            },
            cancellationToken)).ConfigureAwait(false);
        return failedReturn.Outcome == DurableCommandOutcome.Committed
            ? DurableSegmentResult.Terminal
            : Conflict(failedReturn);
    }

    private sealed record BranchReturnCommit(
        StructuredExecutionState Execution,
        StreamVersion StreamVersion,
        DurableSegmentResult? Terminal);
}
