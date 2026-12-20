using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;
using OrcaCore.Core.Lifecycle;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal sealed partial class InMemoryExecutionStateAdapter<TState>
{
    private async Task<StructuredExecutionState> RegisterFiberWaitAsync(
        CompiledWorkflowPlan plan,
        StructuredExecutionState state,
        FiberRecord fiber,
        CompiledInstruction instruction,
        WorkflowInstance<TState> instance,
        WorkflowEventContract eventContract,
        CorrelationId? correlationId,
        CancellationToken cancellationToken)
    {
        ContractMismatch? mismatch = null;
        using var registration = contracts?.PrepareWait(eventContract, out mismatch);
        if (mismatch is not null)
        {
            var error = global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter
                .DefinitionException(mismatch.Diagnostic);
            if (!instance.Lifetime.IsAccepted) throw error;
            FailExecutionBoundary(state, fiber, instruction, instance, error);
            return activeExecution!;
        }

        var advanced = Advance(plan, state, fiber, instruction);
        var advancedFiber = advanced.Fibers[fiber.Id];
        if (instance.Status == global::OrcaCore.WorkflowInstanceStatus.Running)
        {
            WorkflowLifecycleTransition.FireOrThrow(instance, LifecycleTrigger.EnterWait);
        }

        var registeredAt = timeProvider.GetUtcNow();
        var deadline = instruction.WaitTimeout.HasValue
            ? registeredAt.Add(instruction.WaitTimeout.Value)
            : (DateTimeOffset?)null;
        RuntimeWaitRecord? runtimeWait = null;
        try
        {
            runtimeWait = instance.EnterWait(
                eventContract,
                correlationId,
                BranchIdForFiber(plan, state, fiber),
                registeredAt,
                instruction.Path,
                deadline,
                (matched, resumeToken) => ResumeFiberAsync(fiber.Id, runtimeWait!, matched, resumeToken),
                fiber.Id,
                fiber.OwningScopeId,
                instruction.Subscription);
        }
        catch (AmbiguousWaitRegistrationException exception) when (instance.Lifetime.IsAccepted)
        {
            // Commit an accepted workflow failure through the owning fiber.
            // Throwing here would make event delivery restore a wait whose fiber already advanced.
            FailExecutionBoundary(state, fiber, instruction, instance, exception);
            return activeExecution!;
        }
        waitsByFiber[fiber.Id] = runtimeWait;
        if (instruction.WaitTimeout is { } waitTimeout)
        {
            suspensionScheduler.RegisterStructuredWaitTimeout(
                instance,
                runtimeWait,
                waitTimeout,
                timeoutToken => FailTimedOutWaitAsync(
                    fiber.Id,
                    runtimeWait,
                    instruction,
                    eventContract,
                    correlationId,
                    timeoutToken));
        }

        var blockedFibers = new Dictionary<FiberId, FiberRecord>(advanced.Fibers)
        {
            [fiber.Id] = FiberReducer.Block(
                advancedFiber,
                FiberBlockedReason.Wait,
                runtimeWait.WaitId.ToString())
        };
        activeExecution = advanced with
        {
            Fibers = blockedFibers,
            Scheduler = FiberScheduler.CompleteTurn(
                advanced.Scheduler,
                fiber.Id,
                requeueSelected: false)
        };
        if (registration is not null) instance.Lifetime.PublishReader(registration);
        await instance.MatchPendingEventAsync(
            runtimeWait,
            timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);
        return activeExecution;
    }

    private async Task FailTimedOutWaitAsync(
        FiberId fiberId,
        RuntimeWaitRecord wait,
        CompiledInstruction instruction,
        WorkflowEventContract eventContract,
        CorrelationId? correlationId,
        CancellationToken cancellationToken)
    {
        var execution = activeExecution ??
            throw new InvalidOperationException("The structured execution state is not initialized.");
        var instance = activeInstance ??
            throw new InvalidOperationException("The workflow instance is not initialized.");
        if (!execution.Fibers.TryGetValue(fiberId, out var fiber) ||
            fiber.Phase != FiberPhase.Blocked ||
            !waitsByFiber.TryGetValue(fiberId, out var owned) || !ReferenceEquals(owned, wait))
        {
            return;
        }

        var exception = wait.Subscription is { } subscription
            ? global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.WaitTimeout(subscription.Name, correlationId)
            : global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.WaitTimeout(
                eventContract, correlationId!);
        var failure = CreateFiberFailure(execution, fiber, instruction, exception);
        var failedExecution = fiber.OwningScopeId is { } owner
            ? execution.Scopes[owner].Kind == CompiledScopeKind.ForEach
                ? ScopeReducer.RecordForEachTerminal(execution, activePlan!.GetScope(execution.Scopes[owner].ScopePlanId),
                    owner, fiber.Id, resultPayload: null, failure, options.MaxConcurrentExecutionPathsPerInstance).State
                : ScopeReducer.RecordChildTerminals(execution, owner, [ChildTerminalOutcome.Failed(fiber.Id, failure)]).State
            : FailFiberAndAncestors(execution, fiber, failure);
        activeExecution = failedExecution;
        waitsByFiber.Remove(fiberId);
        wait.MarkTimeoutCommitted();
        irreversibleProgress++;
        CancelTerminalFiberWaits(activeExecution);
        if (fiber.OwningScopeId is { } scopeId)
        {
            if (activeExecution.Scopes[scopeId].Phase == ExecutionScopePhase.Failed)
            {
                FailScope(activeExecution, activeExecution.Scopes[scopeId], instance);
                return;
            }
        }
        else if (activeExecution.Fibers[activeExecution.RootFiberId].Phase == FiberPhase.Failed)
        {
            FailInstance(instance, failure, instruction.Path);
            return;
        }

        try { await RunUntilBoundaryAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (instance.Lifetime.IsAccepted &&
            !cancellationToken.IsCancellationRequested && !instance.Lifetime.IsTerminal &&
            !(error is OperationCanceledException cancelled &&
              instance.Lifetime.IsStoppingCancellation(cancelled, cancellationToken)))
        {
            var current = activeExecution!;
            var currentFiber = current.Fibers[FiberScheduler.SelectNext(current.Scheduler) ?? current.RootFiberId];
            FailExecutionBoundary(current, currentFiber, activePlan!.GetInstruction(currentFiber.InstructionId),
                instance, error);
        }
    }

    private StructuredExecutionState RegisterFiberDelay(
        CompiledWorkflowPlan plan,
        StructuredExecutionState state,
        FiberRecord fiber,
        CompiledInstruction instruction,
        WorkflowInstance<TState> instance,
        TimeSpan duration)
    {
        var advanced = Advance(plan, state, fiber, instruction);
        var advancedFiber = advanced.Fibers[fiber.Id];
        var timer = suspensionScheduler.RegisterStructuredDelay(
            instance,
            duration,
            BranchIdForFiber(plan, state, fiber),
            cancellationToken => ResumeTimerFiberAsync(fiber.Id, cancellationToken));
        timersByFiber[fiber.Id] = timer;
        return advanced with
        {
            Fibers = new Dictionary<FiberId, FiberRecord>(advanced.Fibers)
            {
                [fiber.Id] = FiberReducer.Block(
                    advancedFiber,
                    FiberBlockedReason.Timer,
                    timer.TimerId.ToString())
            },
            Scheduler = FiberScheduler.CompleteTurn(
                advanced.Scheduler,
                fiber.Id,
                requeueSelected: false)
        };
    }
}
