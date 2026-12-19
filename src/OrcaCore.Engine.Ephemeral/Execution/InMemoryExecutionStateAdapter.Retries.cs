using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal sealed partial class InMemoryExecutionStateAdapter<TState>
{
    private StepTransition BlockForRetry(
        StructuredExecutionState state,
        FiberRecord fiber,
        CompiledInstruction instruction,
        WorkflowInstance<TState> instance,
        int attempt,
        TimeSpan backoff)
    {
        var retryNotBefore = timeProvider.GetUtcNow().Add(backoff);
        var retryFiber = fiber with
        {
            RetryAttempt = attempt,
            RetryNotBefore = backoff > TimeSpan.Zero ? retryNotBefore : null
        };
        if (backoff == TimeSpan.Zero)
        {
            return new StepTransition(
                state with
                {
                    Fibers = new Dictionary<FiberId, FiberRecord>(state.Fibers)
                    {
                        [fiber.Id] = retryFiber
                    },
                    Scheduler = FiberScheduler.CompleteTurn(
                        state.Scheduler,
                        fiber.Id,
                        requeueSelected: true)
                },
                InstanceTerminated: false);
        }

        return BlockUntilRetry(state, retryFiber, instruction, instance, retryNotBefore);
    }

    private StepTransition BlockUntilRetry(
        StructuredExecutionState state,
        FiberRecord retryFiber,
        CompiledInstruction instruction,
        WorkflowInstance<TState> instance,
        DateTimeOffset retryNotBefore)
    {
        var obligationId = $"retry:{instruction.Id.Value}:{retryFiber.Id.Value}:{retryFiber.RetryAttempt}";
        var blocked = FiberReducer.Block(
            retryFiber,
            FiberBlockedReason.Retry,
            obligationId);
        var blockedState = state with
        {
            Fibers = new Dictionary<FiberId, FiberRecord>(state.Fibers)
            {
                [retryFiber.Id] = blocked
            },
            Scheduler = FiberScheduler.CompleteTurn(
                state.Scheduler,
                retryFiber.Id,
                requeueSelected: false)
        };
        _ = AwaitRetryAndResumeAsync(retryFiber.Id, obligationId, retryNotBefore, instance);
        return new StepTransition(blockedState, InstanceTerminated: false);
    }

    private Task AwaitRetryAndResumeAsync(FiberId fiberId, string obligationId, DateTimeOffset retryNotBefore, WorkflowInstance<TState> instance) =>
        instance.Lifetime.RunAsync(EphemeralWorkKind.RetryContinuation,
            () => RunRetryContinuationAsync(fiberId, obligationId, retryNotBefore, instance));

    private async Task RunRetryContinuationAsync(
        FiberId fiberId,
        string obligationId,
        DateTimeOffset retryNotBefore,
        WorkflowInstance<TState> instance)
    {
        try
        {
            using var instanceCancellation = instance.CreateLinkedExecutionToken(CancellationToken.None);
            using var waitingCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                instanceCancellation.Token, instance.Lifetime.TerminalCancellation);
            var remaining = retryNotBefore - timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero) await Task.Yield();
            while (remaining > TimeSpan.Zero)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(ExecutionDeadline.NextWake(remaining).TotalMilliseconds)), timeProvider, waitingCancellation.Token).ConfigureAwait(false);
                remaining = retryNotBefore - timeProvider.GetUtcNow();
            }

            if (instance.Lifetime.IsTerminal) return;

            await yieldContinuationScheduler.ResumeAsync(
                instance,
                instance.InstanceId,
                async cancellationToken =>
                {
                    var execution = activeExecution;
                    if (execution is null ||
                        !execution.Fibers.TryGetValue(fiberId, out var blocked) ||
                        blocked.Phase != FiberPhase.Blocked ||
                        blocked.Blocked != new FiberBlock(FiberBlockedReason.Retry, obligationId))
                    {
                        return;
                    }

                    // The delay only makes this position a candidate. Keep the
                    // original absolute eligibility even across capacity waits.
                    if (timeProvider.GetUtcNow() < retryNotBefore)
                    {
                        _ = AwaitRetryAndResumeAsync(fiberId, obligationId, retryNotBefore, instance);
                        return;
                    }

                    activeExecution = execution with
                    {
                        Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                        {
                            [fiberId] = FiberReducer.Resume(blocked)
                        },
                        Scheduler = FiberScheduler.EnqueueResumed(execution.Scheduler, [fiberId])
                    };
                    await RunUntilBoundaryAsync(cancellationToken).ConfigureAwait(false);
                },
                onSnapshotCommitted,
                instanceCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Instance or engine cancellation owns the terminal transition.
        }
        catch (Exception exception)
        {
            await yieldContinuationScheduler.OnReaderAsync(instance, () =>
                HandleBackgroundResumeFailure(instance, fiberId, $"{obligationId}:resume", exception)).ConfigureAwait(false);
        }
    }
}
