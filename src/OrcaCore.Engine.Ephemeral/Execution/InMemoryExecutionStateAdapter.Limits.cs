using OrcaCore.Abstractions.Errors;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal sealed partial class InMemoryExecutionStateAdapter<TState>
{
    private async Task<bool> HandleBranchReturnAsync(
        CompiledWorkflowPlan plan,
        StructuredExecutionState execution,
        FiberRecord fiber,
        WorkflowInstance<TState> instance)
    {
        BranchTerminalTransition returned;
        try
        {
            returned = await EvaluateAsync(instance, _ => ReturnBranch(plan, execution, fiber)).ConfigureAwait(false);
            if (instance.Lifetime.IsTerminal) return false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var instruction = plan.GetInstruction(fiber.InstructionId);
            if (fiber.OwningScopeId is not { } id || execution.Scopes[id].Kind != CompiledScopeKind.ForEach)
            {
                FailExecutionBoundary(execution, fiber, instruction, instance, exception);
                return false;
            }

            // A failed Return is an item outcome. It frees that item's slot and
            // participates in the same ordered join as an ordinary step failure.
            var failure = CreateFiberFailure(execution, fiber, instruction, exception);
            var transition = ScopeReducer.RecordForEachTerminal(execution, plan.GetScope(execution.Scopes[id].ScopePlanId),
                id, fiber.Id, resultPayload: null, failure, options.MaxConcurrentExecutionPathsPerInstance);
            returned = new BranchTerminalTransition(transition.State, id, transition.ScopeBecameJoinable);
        }

        activeExecution = returned.State;
        irreversibleProgress++;
        CancelTerminalFiberWaits(activeExecution);
        var completedScope = activeExecution.Scopes[returned.ScopeId];
        if (completedScope.Phase == ExecutionScopePhase.Failed)
        {
            FailScope(activeExecution, completedScope, instance);
            return false;
        }

        if (returned.ScopeBecameJoinable)
        {
            activeExecution = await MergeAndResumeAsync(
                plan,
                activeExecution,
                activeExecution.Scopes[returned.ScopeId],
                instance).ConfigureAwait(false);
        }

        return !instance.Lifetime.IsTerminal;
    }

}
