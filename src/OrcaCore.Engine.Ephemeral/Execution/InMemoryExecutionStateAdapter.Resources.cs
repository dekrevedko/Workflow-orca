using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Ephemeral.Governance;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal sealed partial class InMemoryExecutionStateAdapter<TState>
{
    private readonly Dictionary<FiberId, CancellationTokenSource> ordinaryWaits = [];

    private void RetireResourceWaits(StructuredExecutionState? state)
    {
        if (ordinaryWaits.Count == 0) return;
        foreach (var (id, source) in ordinaryWaits.ToArray())
        {
            if (state is not null && state.Fibers.TryGetValue(id, out var fiber) &&
                fiber.Phase == FiberPhase.Blocked && fiber.Blocked?.Reason == FiberBlockedReason.Resource)
                continue;
            ordinaryWaits.Remove(id);
            source.Cancel();
            source.Dispose();
        }
    }

    private StepTransition BlockForResourceGrant(
        StructuredExecutionState state,
        FiberRecord fiber,
        CompiledInstruction instruction,
        WorkflowInstance<TState> instance)
    {
        var obligationId = $"transient:{instruction.Policy.TransientPoolKey ?? "global"}:{fiber.Id.Value}";
        var blockedFiber = FiberReducer.Block(fiber, FiberBlockedReason.Resource, obligationId);
        var blockedState = state with
        {
            Fibers = new Dictionary<FiberId, FiberRecord>(state.Fibers)
            {
                [fiber.Id] = blockedFiber
            },
            Scheduler = FiberScheduler.CompleteTurn(
                state.Scheduler,
                fiber.Id,
                requeueSelected: false)
        };
        var retirement = CancellationToken.None;
        if (instruction.Policy.Resource is not null)
        {
            var source = new CancellationTokenSource();
            ordinaryWaits.Add(fiber.Id, source);
            retirement = source.Token;
        }
        _ = AwaitResourceGrantAndResumeAsync(
            fiber.Id,
            blockedFiber.Blocked!,
            instruction.StepType,
            instruction.Policy.TransientPoolKey,
            instruction.Policy.Resource,
            retirement,
            instance);
        return new StepTransition(blockedState, InstanceTerminated: false);
    }

    private Task AwaitResourceGrantAndResumeAsync(FiberId fiberId, FiberBlock expectedBlock, Type? exactStepType,
        string? poolKey, ExecutionResourceBinding? resource, CancellationToken retirement, WorkflowInstance<TState> instance) =>
        instance.Lifetime.RunAsync(EphemeralWorkKind.ResourceContinuation,
            () => RunResourceContinuationAsync(fiberId, expectedBlock, exactStepType, poolKey, resource, retirement, instance));

    private async Task RunResourceContinuationAsync(
        FiberId fiberId,
        FiberBlock expectedBlock,
        Type? exactStepType,
        string? poolKey,
        ExecutionResourceBinding? resource,
        CancellationToken retirement,
        WorkflowInstance<TState> instance)
    {
        var obligationId = expectedBlock.ObligationId;
        GovernanceLease? lease = null;
        Exception? releaseFailure = null;
        using var instanceCancellation = instance.CreateLinkedExecutionToken(CancellationToken.None);
        try
        {
            using var waitingCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                instanceCancellation.Token, instance.Lifetime.TerminalCancellation, retirement);
            lease = resource is null
                ? await governance.EnterStepAsync(exactStepType, poolKey, waitingCancellation.Token).ConfigureAwait(false)
                : await governance.WaitForOrdinaryAsync(resource, waitingCancellation.Token)
                    .ConfigureAwait(false);
            if (options.ResourceGrantObserved is { } acquired)
                await acquired(instance.InstanceId, EphemeralResourceGrantStage.Acquired, instanceCancellation.Token).ConfigureAwait(false);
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
                        !ReferenceEquals(blocked.Blocked, expectedBlock))
                    {
                        return;
                    }

                    try
                    {
                        if (ordinaryWaits.Remove(fiberId, out var source)) source.Dispose();
                        grantedStepLeases[fiberId] = lease;
                        lease = null;
                        if (options.ResourceGrantObserved is { } transferred)
                            await transferred(instance.InstanceId, EphemeralResourceGrantStage.Transferred, cancellationToken).ConfigureAwait(false);
                        activeExecution = execution with
                        {
                            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                            {
                                [fiberId] = FiberReducer.Resume(blocked)
                            },
                            Scheduler = FiberScheduler.EnqueueResumed(execution.Scheduler, [fiberId])
                        };
                        await RunUntilBoundaryAsync(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        // The map belongs to this lane turn. A later turn may install
                        // another grant before this continuation's producer returns.
                        if (grantedStepLeases.Remove(fiberId, out var unconsumed))
                        {
                            try { await unconsumed.DisposeAsync().ConfigureAwait(false); }
                            catch (Exception exception) { releaseFailure = exception; }
                        }
                    }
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
        finally
        {
            // A forced stop can retire the queued item before asynchronous linked
            // cancellation reaches it. Deliver the signal before disposing its source.
            if (instance.Status is WorkflowInstanceStatus.Cancelled or WorkflowInstanceStatus.Terminated or WorkflowInstanceStatus.TimedOut)
                await instance.Lifetime.DispatchCancellation(instanceCancellation).ConfigureAwait(false);
            try
            {
                if (lease is not null)
                {
                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                releaseFailure ??= exception;
            }
            if (releaseFailure is { } failure)
            {
                await yieldContinuationScheduler.OnReaderAsync(instance, () =>
                    HandleBackgroundResumeFailure(instance, fiberId, $"{obligationId}:release", failure)).ConfigureAwait(false);
            }
        }
    }
}
