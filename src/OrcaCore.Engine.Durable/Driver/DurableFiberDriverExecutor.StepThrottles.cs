using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private static string StepThrottleObligation(
        FiberRecord fiber,
        CompiledInstruction instruction) =>
        $"step-throttle:{instruction.Id.Value}:{fiber.Id.Value}";

    private bool ReserveStepThrottle(
        CompiledInstruction instruction, StepThrottleOwner owner,
        Dictionary<StepThrottleOwner, DurableStepThrottleLease> grants)
    {
        if (grants.ContainsKey(owner)) return true;
        if (!stepThrottles.TryEnter(instruction.StepType, out var lease)) return false;
        grants.Add(owner, lease);
        return true;
    }

    private bool TryFindBlockedStepThrottle(
        StructuredExecutionState execution,
        out FiberRecord fiber,
        out CompiledInstruction instruction)
    {
        foreach (var candidate in execution.Fibers.Values
                     .Where(candidate =>
                         candidate.Phase == FiberPhase.Blocked &&
                         candidate.Blocked?.Reason == FiberBlockedReason.Resource &&
                         candidate.Blocked.ObligationId.StartsWith(
                             "step-throttle:",
                             StringComparison.Ordinal))
                     .OrderBy(candidate => candidate.Id.Value, StringComparer.Ordinal))
        {
            var candidateInstruction = plan.GetInstruction(candidate.InstructionId);
            if (candidateInstruction.Kind == CompiledInstructionKind.Step &&
                candidateInstruction.StepType is { } stepType &&
                stepThrottles.IsConfigured(stepType))
            {
                fiber = candidate;
                instruction = candidateInstruction;
                return true;
            }
        }

        fiber = null!;
        instruction = null!;
        return false;
    }

    private async ValueTask<(DurableStepThrottleLease? Lease, DurableSegmentResult? Stopped)> WaitForThrottleAsync(
        DurableDriverContext context, StructuredExecutionState execution, FiberRecord fiber,
        CompiledInstruction instruction, CancellationToken cancellationToken)
    {
        var stepType = instruction.StepType ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Blocked step throttle '{instruction.Path}' has no exact step type.");
        using var admissionCancellation = context.Processor.Runtime.TryEnterStep(
            context.InstanceId, cancellationToken, waitingForCapacity: true);
        if (admissionCancellation is null)
            return (null, LocalAdmissionBusy());
        // Closing host admission must unblock a capacity waiter. Never pass this
        // linked token to an entered step, its return or its outcome commit.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(
            admissionCancellation.Token, context.AdmissionToken);
        DurableStepThrottleLease? lease;
        try
        {
            lease = ExecutionDeadline.Earliest(execution.WorkflowDeadline, fiber.TimeoutDeadline) is { } deadline
                ? await stepThrottles.EnterBeforeDeadlineAsync(stepType, deadline, context.TimeProvider,
                    wait.Token, () => DecisionTimeAsync(context, wait.Token)).ConfigureAwait(false)
                : await stepThrottles.EnterAsync(stepType, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.AdmissionToken.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            return (null, new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted, "Capacity admission stopped."));
        }
        catch (OperationCanceledException) when (admissionCancellation.OperatorCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            // A capacity waiter owns no physical work. Re-read the control decision
            // without turning admission cancellation into a failed continuation.
            return (null, new DurableSegmentResult(DurableSegmentOutcome.Conflict, "Capacity wait stopped."));
        }
        return (lease, null);
    }

    private async Task<NoRunnableResolution> ReadmitBlockedStepThrottleAsync(
        DurableDriverContext context,
        StructuredExecutionState execution,
        TState state,
        List<DurableOwnedObligationState> ownedObligations,
        StreamVersion currentVersion,
        int commands,
        FiberRecord fiber,
        CompiledInstruction instruction,
        Dictionary<StepThrottleOwner, DurableStepThrottleLease> grantedStepThrottles,
        CancellationToken cancellationToken)
    {
        var owner = new StepThrottleOwner(context.InstanceId, fiber.Id);
        var (lease, stopped) = await WaitForThrottleAsync(context, execution, fiber, instruction,
            cancellationToken).ConfigureAwait(false);
        if (stopped is not null)
            return new NoRunnableResolution(execution, state, currentVersion, commands, stopped);
        var retained = false;
        try
        {
            if (context.AdmissionToken.IsCancellationRequested)
                return new(execution, state, currentVersion, commands,
                    new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted, "Capacity admission stopped."));
            var resumed = FiberReducer.Resume(fiber);
            execution = execution with
            {
                Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                {
                    [fiber.Id] = resumed
                },
                Scheduler = FiberScheduler.EnqueueResumed(
                    execution.Scheduler,
                    [fiber.Id])
            };
            var committed = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                new DurableYieldCommand(
                    CommandId.New(),
                    context.InstanceId,
                    context.TimeProvider.GetUtcNow(),
                    $"{instruction.Path}:step-throttle-{(lease is null ? "expired" : "granted")}",
                    BuildEnvelope(context, execution, state, ownedObligations))
                {
                    ExpectedStreamVersion = currentVersion
                },
                cancellationToken)).ConfigureAwait(false);
            if (committed.Outcome != DurableCommandOutcome.Committed)
            {
                return new NoRunnableResolution(
                    execution,
                    state,
                    currentVersion,
                    commands,
                    Conflict(committed));
            }

            if (lease is not null && !grantedStepThrottles.TryAdd(owner, lease))
            {
                throw new InvalidOperationException(
                    $"Step-throttle admission for '{owner}' was granted more than once.");
            }

            retained = lease is not null;
            return new NoRunnableResolution(
                execution,
                state,
                committed.StreamVersion,
                checked(commands + 1));
        }
        finally
        {
            if (!retained && lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

}
