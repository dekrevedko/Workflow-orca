using System.Diagnostics;
using System.Text;
using System.Reflection;
using System.Runtime.ExceptionServices;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Building;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using OrcaCore.Core.Execution;
using OrcaCore.Core.Internal;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private async ValueTask<ExecutedStep> ExecuteStepAsync(
        DurableCommandRuntime.StepCancellationScope invocation,
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction,
        TState rootState,
        EventEnvelope? resumedEvent,
        TimeProvider timeProvider,
        IReadOnlyList<DurableOwnedObligationState> ownedObligations,
        DurablePolicyWinnerSelector? decision,
        CancellationToken cancellationToken,
        Func<ValueTask<bool>>? authorizeEntry)
    {
        try
        {
            return await ExecuteStepCoreAsync(invocation, execution, fiber, instruction, rootState, resumedEvent,
                timeProvider, ownedObligations, decision, cancellationToken, authorizeEntry).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (decision is not null) await decision.ObserveExceptionAsync(error).ConfigureAwait(false);
            throw;
        }
    }

    private async ValueTask<ExecutedStep> ExecuteStepCoreAsync(
        DurableCommandRuntime.StepCancellationScope invocation,
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction,
        TState rootState,
        EventEnvelope? resumedEvent,
        TimeProvider timeProvider,
        IReadOnlyList<DurableOwnedObligationState> ownedObligations,
        DurablePolicyWinnerSelector? decision,
        CancellationToken cancellationToken,
        Func<ValueTask<bool>>? authorizeEntry)
    {
        var operationId = StepOperationId.Parse(
            fiber.LogicalOperationKey ?? LogicalOperationKey(execution, fiber, instruction));
        var stepExecution = StepContextContracts.CreateExecution(
            execution.InstanceId,
            operationId,
            fiber.RetryAttempt > 0 ? fiber.RetryAttempt : 1);
        var leaseContext = ResolveLeaseExecutionContext(fiber, ownedObligations);
        var forEachItem = ResolveForEachItemContext(execution, fiber);
        object step;
        try
        {
            step = ResolveStep(instruction);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled step factory '{instruction.Path}' failed.",
                exception.InnerException);
        }

        if (fiber.OwningScopeId is null)
        {
            if (step is not IStep<TState> rootStep)
            {
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    $"Compiled root step '{instruction.Path}' does not implement " +
                    $"IStep<{typeof(TState).Name}>.");
            }

            var stepContext = StepContextContracts.Create(
                rootState,
                stepExecution,
                resumedEvent,
                timeProvider,
                forEachItem,
                resourceLease: leaseContext);
            async ValueTask<StepResult> InvokeRoot()
            {
                await AuthorizePreparedStepAsync(invocation.Local, authorizeEntry, ExecutionDeadline.Earliest(execution.WorkflowDeadline, fiber.TimeoutDeadline), decision, cancellationToken).ConfigureAwait(false);
                using var evidence = new Definitions.ProtectedEffectScope(invocation.Dispatch?.EvidenceCorrelation);
                try
                {
                    return await rootStep.ExecuteAsync(stepContext, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    return BusinessFailure(error);
                }
            }
            var result = await (decision is null ? InvokeRoot() : decision.ObserveAsync(InvokeRoot, cancellationToken)).ConfigureAwait(false);
            if (result is not StepResult.Failed && plan.DetachedAttemptState)
            {
                var bytes = CoreWorkflowValueCodec.Serialize(stepContext.State, typeof(TState), out var detached);
                var completionState = result is StepResult.Completed
                    ? new SerializedPayload(CoreWorkflowValueCodec.Format, bytes)
                    : null;
                return new ExecutedStep(execution, fiber, result, (TState)detached!, completionState);
            }
            return new ExecutedStep(execution, fiber, result, result is StepResult.Failed ? rootState : stepContext.State);
        }

        var branch = ResolveBranch(execution, fiber);
        var localPayload = new StructuredSerializedValue(
            branch.Input.BranchStateType,
            branch.Input.BranchStateSchemaIdentity,
            fiber.LocalStatePayload ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Branch state payload is missing."));
        var localState = codec.Deserialize(localPayload) ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Branch state deserialized to null.");
        StepResult branchResult;
        try
        {
            async ValueTask<StructuredStepInvocationResult> Invoke()
            {
                try
                {
                    await AuthorizePreparedStepAsync(invocation.Local, authorizeEntry, ExecutionDeadline.Earliest(execution.WorkflowDeadline, fiber.TimeoutDeadline), decision, cancellationToken).ConfigureAwait(false);
                    using var evidence = new Definitions.ProtectedEffectScope(invocation.Dispatch?.EvidenceCorrelation);
                    return await StructuredInvocationCache.ExecuteStepAsync(
                        branch.Input.BranchStateType, step, localState, stepExecution, resumedEvent,
                        timeProvider, forEachItem, leaseContext, cancellationToken, wrapExceptions: false,
                        stepFailure: static error => new AuthoredStepException(error)).ConfigureAwait(false);
                }
                catch (AuthoredStepException error)
                {
                    return new StructuredStepInvocationResult(BusinessFailure(error.InnerException!), localState);
                }
            }
            var branchInvocation = await (decision is null ? Invoke() : decision.ObserveAsync(Invoke, cancellationToken))
                .ConfigureAwait(false);
            branchResult = branchInvocation.Result;
            localState = branchInvocation.State;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled branch step '{instruction.Path}' failed.",
                exception.InnerException);
        }

        var updatedFiber = branchResult is StepResult.Failed && plan.DetachedAttemptState
            ? fiber
            : fiber with
            {
                LocalStatePayload = codec.Serialize(
                    localState,
                    branch.Input.BranchStateType,
                    branch.Input.BranchStateSchemaIdentity).Payload
            };
        var fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
        {
            [fiber.Id] = updatedFiber
        };
        return new ExecutedStep(execution with { Fibers = fibers }, updatedFiber, branchResult, rootState);
    }

    private static ForEachItemContext? ResolveForEachItemContext(
        StructuredExecutionState execution,
        FiberRecord fiber)
    {
        if (fiber.OwningScopeId is not { } scopeId ||
            !execution.Scopes.TryGetValue(scopeId, out var scope) ||
            scope.Kind != CompiledScopeKind.ForEach)
        {
            return null;
        }

        var index = scope.ForEach?.ItemIndexByFiber.TryGetValue(fiber.Id, out var itemIndex) == true
            ? itemIndex
            : throw new InvalidOperationException(
                $"ForEach scope '{scopeId}' has no item index for fiber '{fiber.Id}'.");
        return new ForEachItemContext(index);
    }

    private sealed class AuthoredStepException(Exception error) : Exception(error.Message, error);
    private sealed class UnhandledStepException(Exception error) : OrcaCoreException("WF-STEP-UNHANDLED", error.Message)
    {
        internal string TypeName { get; } = error.GetType().Name;
    }

    private static StepResult.Failed BusinessFailure(Exception error) =>
        new(error as OrcaCoreException ?? new UnhandledStepException(error));

    private object ResolveStep(CompiledInstruction instruction)
    {
        if (instruction.StepType is { } stepType)
        {
            if (serviceProvider is null)
            {
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    $"Named step '{stepType.FullName}' requires a host service provider.");
            }

            return serviceProvider.GetService(stepType) ?? throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Named step '{stepType.FullName}' is not registered in the host service provider.");
        }

        var factory = instruction.Operation ?? throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
            $"Compiled step '{instruction.Path}' has no executable binding.");
        return StructuredInvocationCache.Invoke(factory) ?? throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
            $"Compiled step factory '{instruction.Path}' returned null.");
    }

    private async ValueTask<PolicyExecutedStep> ExecutePolicyStepAsync(
        DurableDriverContext context,
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction,
        TState state,
        EventEnvelope? resumedEvent,
        IReadOnlyList<DurableOwnedObligationState> ownedObligations,
        DurableStepThrottleLease stepThrottleLease,
        CancellationToken cancellationToken,
        Func<ValueTask<bool>>? authorizeEntry,
        DurableCommandRuntime.StepCancellationScope stepCancellation)
    {
        var committedExecution = execution;
        var committedFiber = fiber;
        var committedState = new SerializedPayload(CoreWorkflowValueCodec.Format,
            CoreWorkflowValueCodec.Serialize(state, typeof(TState), out var detached));
        var attemptState = plan.DetachedAttemptState && fiber.OwningScopeId is null ? (TState)detached! : state;
        var insideLease = ResolveLeaseExecutionContext(fiber, ownedObligations) is not null;
        CancellationTokenSource? timeoutCancellation = null;
        ITimer? timeoutTimer = null;
        DurablePolicyWinnerSelector? decision = null;
        var timeoutOwnership = new object();
        var timeoutDisposed = false;
        Task? timeoutCancellationWork = null;
        Task? physicalCompletion = null;
        var timedOut = 0;
        try
        {
            var policyToken = stepCancellation.Token;
            if (ExecutionDeadline.Earliest(execution.WorkflowDeadline, fiber.TimeoutDeadline) is { } deadline)
            {
                var now = await DecisionTimeAsync(context, cancellationToken).ConfigureAwait(false);
                var remaining = deadline - now;
                if (remaining <= TimeSpan.Zero)
                {
                    return TimedOutPolicyStep(
                        context,
                        committedExecution,
                        committedFiber,
                        committedState,
                        instruction,
                        workflowExpired: execution.WorkflowDeadline <= now);
                }

                async ValueTask<DateTimeOffset> ReadClockAsync()
                {
                    try { return await DecisionTimeAsync(context, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception error) { throw new AdmissionValidationException(error); }
                }

                timeoutCancellation = CancellationTokenSource.CreateLinkedTokenSource(policyToken);
                decision = new DurablePolicyWinnerSelector(context.TimeProvider, deadline,
                    () =>
                    {
                        lock (timeoutOwnership)
                        {
                            if (timeoutDisposed) return;
                            Interlocked.Exchange(ref timedOut, 1);
                            timeoutCancellationWork = timeoutCancellation.CancelAsync();
                        }
                    },
                    error => error is OperationCanceledException &&
                        (cancellationToken.IsCancellationRequested || stepCancellation.OperatorCancellationRequested),
                    () => stepCancellation.OperatorCancellationRequested, execution.WorkflowDeadline, ReadClockAsync);

                async Task NotifyAsync()
                {
                    TimeSpan? remainder;
                    try
                    {
                        var observedAt = await decision.ReadTimeAsync().ConfigureAwait(false);
                        lock (timeoutOwnership)
                        {
                            if (timeoutDisposed) return;
                            remainder = decision.OnTimer(observedAt);
                        }
                    }
                    catch (AdmissionValidationException)
                    {
                        // A failed clock read grants neither a result nor an early expiry.
                        remainder = TimeSpan.FromSeconds(1);
                    }
                    if (remainder is { } next)
                    {
                        try { timeoutTimer!.Change(ExecutionDeadline.NextWake(next), Timeout.InfiniteTimeSpan); }
                        catch (ObjectDisposedException) { /* Settlement may close the timer after classification. */ }
                    }
                }

                // Arm only after assignment: Change may synchronously deliver a callback.
                timeoutTimer = context.TimeProvider.CreateTimer(
                    ignored => _ = NotifyAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                await NotifyAsync().ConfigureAwait(false);
                policyToken = timeoutCancellation.Token;
            }

            try
            {
                // A provider verdict may still fail before author entry. Do not
                // convert that infrastructure failure into a business timeout.
                var owner = DurableInstanceOwner.For(context.InstanceId);
                PhysicalDispatch? dispatch = null;
                CancellationTokenSource? supervision = null;
                Task? monitor = null;
                var entryConfirmed = false;
                async ValueTask<bool> ConfirmEntryAsync()
                {
                    if (context.AdmissionToken.IsCancellationRequested || !context.CanEnter(owner) ||
                        stepCancellation.Local is { CanEnter: false }) return false;
                    if (insideLease && context.Processor.Definitions?.Contracts?.Effects is { } effects &&
                        effects.Rule(plan, instruction) is { } rule && effects.Source(rule.Issuer) is null)
                        return false;
                    if (authorizeEntry is not null && !await DurableInstanceOwner.WithinAsync(
                            owner, () => authorizeEntry().AsTask()).ConfigureAwait(false)) return false;
                    if (context.AdmissionToken.IsCancellationRequested) return false;
                    if (owner is not null)
                    {
                        dispatch = instruction.Policy.Resource is not null
                            ? stepCancellation.Dispatch is { } entry
                                ? await owner.ConfirmOrdinaryAsync(entry, cancellationToken, context.AdmissionToken).ConfigureAwait(false)
                                : null
                            : await owner.BeginAsync(checked((long)execution.ContinueAsNewGeneration),
                                fiber.LogicalOperationKey ?? LogicalOperationKey(execution, fiber, instruction),
                                Math.Max(1, fiber.RetryAttempt), insideLease, fiber.TimeoutDeadline, cancellationToken,
                                context.AdmissionToken).ConfigureAwait(false);
                        stepCancellation.Dispatch = dispatch;
                        if (dispatch is null) return false;
                        supervision = new CancellationTokenSource();
                        monitor = owner.WatchAsync(dispatch, stepCancellation, supervision.Token);
                    }
                    if (stepCancellation.Local is { CanEnter: false }) return false;
                    Volatile.Write(ref entryConfirmed, true);
                    return true;
                }
                async Task<ExecutedStep> InvokeAsync()
                {
                    try
                    {
                        return await ExecuteStepAsync(stepCancellation, execution, fiber, instruction, attemptState,
                            resumedEvent, context.TimeProvider, ownedObligations, decision, policyToken,
                            ConfirmEntryAsync).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (dispatch is not null)
                        {
                            await supervision!.CancelAsync().ConfigureAwait(false);
                            await monitor!.ConfigureAwait(false);
                            supervision.Dispose();
                            if (stepCancellation.Local is { Entered: false })
                                await owner!.WithdrawUnenteredAsync(dispatch, localVeto: true).ConfigureAwait(false);
                            else await owner!.ReturnedAsync(dispatch).ConfigureAwait(false);
                        }
                    }
                }
                // Arm the observer before a synchronous author prefix can block this driver.
                var executionTask = Task.Run(() => DurableInstanceOwner.WithinAsync(null, InvokeAsync),
                    CancellationToken.None);
                physicalCompletion = executionTask;
                stepCancellation.RetainUntil(executionTask);
                stepCancellation.Local?.RetainUntil(executionTask);
                PolicyExecutedStep ForcedStop()
                {
                    context.Processor.Runtime.RetainPhysical(stepThrottleLease.RetainUntil(executionTask));
                    ObserveLateAttempt(executionTask);
                    return new PolicyExecutedStep(committedExecution, committedFiber,
                        context.Serializer.Deserialize<TState>(committedState), new StepResult.Completed(),
                        OperatorCancelled: true);
                }

                var observed = decision?.WaitForResultAsync(executionTask);
                if (await Task.WhenAny((Task?)observed ?? executionTask, stepCancellation.ForcedStop)
                    .ConfigureAwait(false) == stepCancellation.ForcedStop)
                    return ForcedStop();

                if (observed is not null && decision is not null)
                {
                    if (!await observed.ConfigureAwait(false))
                    {
                        var retryPending = instruction.Policy.Retry is { } retry &&
                            Math.Max(1, fiber.RetryAttempt) < retry.MaxAttempts &&
                            fiber.TimeoutDeadline is { } stepDeadline &&
                            (execution.WorkflowDeadline is null || stepDeadline < execution.WorkflowDeadline);
                        if (!insideLease || (!retryPending && Volatile.Read(ref entryConfirmed)))
                        {
                            context.Processor.Runtime.RetainPhysical(stepThrottleLease.RetainUntil(executionTask));
                            ObserveLateAttempt(executionTask);
                        }
                        else
                        {
                            var settled = await Task.WhenAny(executionTask, stepCancellation.ForcedStop,
                                decision.WorkflowExpired).ConfigureAwait(false);
                            if (settled == stepCancellation.ForcedStop) return ForcedStop();
                            if (settled == decision.WorkflowExpired)
                            {
                                context.Processor.Runtime.RetainPhysical(stepThrottleLease.RetainUntil(executionTask));
                                ObserveLateAttempt(executionTask);
                                return TimedOutPolicyStep(context, committedExecution, committedFiber, committedState, instruction,
                                    workflowExpired: true);
                            }
                            try
                            {
                                _ = await executionTask.ConfigureAwait(false);
                            }
                            catch (Exception error) when (error is not (AdmissionValidationException or AdmissionRetiredException))
                            {
                                // Late author failures cannot replace the logical timeout. Pre-entry
                                // provider validation/verdicts still reach their typed handlers.
                                // A leased retry must also wait for physical return.
                            }
                        }

                        return TimedOutPolicyStep(
                            context,
                            committedExecution,
                            committedFiber,
                            committedState,
                            instruction, decision.WorkflowExpired.IsCompleted);
                    }
                }

                if (await Task.WhenAny(executionTask, stepCancellation.ForcedStop).ConfigureAwait(false)
                    == stepCancellation.ForcedStop)
                    return ForcedStop();
                var executed = await executionTask.ConfigureAwait(false);
                if (stepCancellation.OperatorCancellationRequested)
                    return new PolicyExecutedStep(committedExecution, committedFiber,
                        context.Serializer.Deserialize<TState>(committedState), new StepResult.Completed(),
                        OperatorCancelled: true);
                if (executed.Result is not StepResult.Failed)
                {
                    return new PolicyExecutedStep(
                        executed.Execution,
                        executed.Fiber,
                        executed.State,
                        executed.Result,
                        OperatorCancelled: false,
                        CompletionState: executed.CompletionState);
                }

                return new PolicyExecutedStep(
                    committedExecution,
                    committedFiber,
                    context.Serializer.Deserialize<TState>(committedState),
                    executed.Result,
                    OperatorCancelled: false);
            }
            catch (AdmissionValidationException error)
            {
                ExceptionDispatchInfo.Capture(error.InnerException!).Throw(); throw;
            }
            catch (AdmissionDeadlineExpiredException)
            {
                return TimedOutPolicyStep(context, committedExecution, committedFiber, committedState, instruction);
            }
            catch (AdmissionRetiredException)
            {
                return new PolicyExecutedStep(committedExecution, committedFiber,
                    context.Serializer.Deserialize<TState>(committedState), new StepResult.Completed(),
                    OperatorCancelled: false, AdmissionRetired: true);
            }
            catch (OperationCanceledException) when (
                stepCancellation.OperatorCancellationRequested &&
                !cancellationToken.IsCancellationRequested)
            {
                return new PolicyExecutedStep(
                    committedExecution,
                    committedFiber,
                    context.Serializer.Deserialize<TState>(committedState),
                    new StepResult.Failed(new WorkflowLifecycleException("Step was cancelled by an operator.")),
                    OperatorCancelled: true);
            }
            catch (OperationCanceledException) when (
                Volatile.Read(ref timedOut) != 0 &&
                !cancellationToken.IsCancellationRequested)
            {
                return TimedOutPolicyStep(
                    context,
                    committedExecution,
                    committedFiber,
                    committedState,
                    instruction);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return FailedPolicyStep(
                    context,
                    committedExecution,
                    committedFiber,
                    committedState,
                    $"{exception.GetType().Name}: {exception.Message}");
            }
        }
        finally
        {
            Task? cancellationWork;
            lock (timeoutOwnership)
            {
                timeoutDisposed = true;
                cancellationWork = timeoutCancellationWork;
            }
            // ITimer.Dispose may synchronously quiesce a callback. It must never own the
            // lock that callback enters; Change has the same outside-lock rule.
            try { timeoutTimer?.Dispose(); }
            finally
            {
                if (timeoutCancellation is { } source)
                {
                    // Callback completion does not imply physical author return. The issued
                    // token (including WaitHandle) belongs to that invocation until it settles.
                    var settled = Task.WhenAll(cancellationWork ?? Task.CompletedTask, physicalCompletion ?? Task.CompletedTask);
                    if (settled.IsCompleted)
                    {
                        _ = settled.Exception;
                        source.Dispose();
                    }
                    else
                    {
                        _ = settled.ContinueWith(completed =>
                        {
                            _ = completed.Exception;
                            source.Dispose();
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
        }
    }

    private static PolicyExecutedStep FailedPolicyStep(
        DurableDriverContext context,
        StructuredExecutionState execution,
        FiberRecord fiber,
        SerializedPayload committedState,
        string message)
    {
        return new PolicyExecutedStep(
            execution,
            fiber,
            context.Serializer.Deserialize<TState>(committedState),
            new StepResult.Failed(new WorkflowLifecycleException(message)),
            OperatorCancelled: false);
    }

    private static PolicyExecutedStep TimedOutPolicyStep(
        DurableDriverContext context,
        StructuredExecutionState execution,
        FiberRecord fiber,
        SerializedPayload committedState,
        CompiledInstruction instruction,
        bool workflowExpired = false)
    {
        if (execution.WorkflowDeadline is { } end &&
            (workflowExpired || fiber.TimeoutDeadline is null || end <= fiber.TimeoutDeadline))
        {
            return new PolicyExecutedStep(execution, fiber, context.Serializer.Deserialize<TState>(committedState),
                new StepResult.Failed(global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.WorkflowDeadline(end)),
                OperatorCancelled: false, WorkflowExpired: true);
        }

        var timeout = instruction.Policy.Timeout ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled timed step '{instruction.Path}' has no timeout.");
        var operationId = StepOperationId.Parse(
            fiber.LogicalOperationKey ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled timed step '{instruction.Path}' has no persisted operation ID."));
        var exception = global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.StepTimeout(
            operationId,
            fiber.RetryAttempt > 0 ? fiber.RetryAttempt : 1,
            timeout);
        return new PolicyExecutedStep(
            execution,
            fiber,
            context.Serializer.Deserialize<TState>(committedState),
            new StepResult.Failed(exception),
            OperatorCancelled: false, StepExpired: true);
    }

    private static void ObserveLateAttempt(Task<ExecutedStep> executionTask)
    {
        global::OrcaCore.Engine.Durable.Diagnostics.OrcaCoreDurableDiagnostics
            .TrackFencedBody(executionTask);
        _ = executionTask.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private StructuredExecutionState StartScope(
        StructuredExecutionState execution,
        FiberRecord parent,
        CompiledInstruction instruction,
        TState rootState)
    {
        var scopePlan = plan.GetScope(new ScopePlanId($"scope:{instruction.Path}"));
        var parentState = ResolveFiberState(execution, parent, rootState);
        if (scopePlan.Kind == CompiledScopeKind.ForEach)
        {
            return ScopeReducer.StartForEachScope(
                execution,
                parent.Id,
                scopePlan,
                MaterializeForEachDescriptors(scopePlan, parentState),
                maxConcurrentExecutionPathsPerInstance).State;
        }

        var materializedInputs = scopePlan.Branches
            .OrderBy(branch => branch.Ordinal)
            .Select(branch => BranchInputMaterializer.Materialize(branch.Input, parentState, InvokeSelector))
            .ToArray();
        var started = ScopeReducer.StartScope(
            execution,
            parent.Id,
            scopePlan);
        var fibers = new Dictionary<FiberId, FiberRecord>(started.State.Fibers);
        for (var index = 0; index < started.ChildFiberIds.Count; index++)
        {
            var childId = started.ChildFiberIds[index];
            fibers[childId] = fibers[childId] with
            {
                LocalStatePayload = materializedInputs[index].Payload.ToArray()
            };
        }

        return started.State with { Fibers = fibers };
    }

    private IReadOnlyList<ForEachItemDescriptor> MaterializeForEachDescriptors(
        CompiledScopePlan scopePlan,
        object parentState)
    {
        var forEach = scopePlan.ForEach ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                "Compiled ForEach contract is missing.");
        if (parentState is not TState typedParent)
        {
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"ForEach parent state must be '{typeof(TState).FullName}'.");
        }

        var items = InvokeSelector(
            forEach.ItemSelector,
            new ReadOnlyParentSnapshot<TState>(typedParent));

        items = ForEachSnapshotMaterializer.Materialize(items, forEach.ItemType);
        var partitionMethod = forEach.Partitioner.GetType().GetMethod("Partition") ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                "ForEach partitioner has no Partition method.");
        var partitions = partitionMethod.Invoke(forEach.Partitioner, [items]) as System.Collections.IEnumerable ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                "ForEach partitioner returned no work descriptors.");
        var inputType = typeof(global::OrcaCore.Core.Building.ForEachItemInput<>)
            .MakeGenericType(forEach.ItemType);
        var branch = scopePlan.Branches.Single();
        var descriptors = new List<ForEachItemDescriptor>();
        foreach (var partition in partitions)
        {
            var partitionType = partition!.GetType();
            var index = (int)(partitionType.GetProperty("Index")?.GetValue(partition) ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    "ForEach partition index is missing."));
            var partitionItems = partitionType.GetProperty("Items")?.GetValue(partition) ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    "ForEach partition items are missing.");
            var input = Activator.CreateInstance(inputType, index, partitionItems) ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    $"Could not create ForEach item input for index '{index}'.");
            var itemState = InvokeSelector(forEach.ItemStateProjector, input);

            descriptors.Add(new ForEachItemDescriptor(
                index,
                codec.Serialize(
                    itemState,
                    branch.Input.BranchStateType,
                    branch.Input.BranchStateSchemaIdentity).Payload));
        }

        return descriptors.OrderBy(descriptor => descriptor.Index).ToArray();
    }

    private object ResolveFiberState(
        StructuredExecutionState execution,
        FiberRecord fiber,
        TState rootState)
    {
        if (fiber.OwningScopeId is null)
        {
            return rootState ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Structured root state is null.");
        }

        var branch = ResolveBranch(execution, fiber);
        return codec.Deserialize(new StructuredSerializedValue(
            branch.Input.BranchStateType,
            branch.Input.BranchStateSchemaIdentity,
            fiber.LocalStatePayload ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Branch state payload is missing."))) ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Branch state deserialized to null.");
    }

    private CorrelationId ResolveWaitCorrelation(
        StructuredExecutionState execution,
        FiberRecord fiber,
        TState rootState,
        CompiledInstruction instruction)
    {
        return InvokeSelector(
                instruction.Operation ??
                    throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                        $"Compiled wait '{instruction.Path}' has no selector."),
                ResolveFiberState(execution, fiber, rootState)) as CorrelationId ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled wait '{instruction.Path}' did not return a CorrelationId.");
    }

    private (CorrelationId CorrelationId, byte[] Payload) ResolvePublish(
        StructuredExecutionState execution,
        FiberRecord fiber,
        TState rootState,
        CompiledInstruction instruction)
    {
        var fiberState = ResolveFiberState(execution, fiber, rootState);
        var correlationId = InvokeSelector(
                instruction.PublishCorrelationSelector ??
                    throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                        $"Compiled publish '{instruction.Path}' has no correlation selector."),
                fiberState) as CorrelationId ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled publish '{instruction.Path}' did not return a CorrelationId.");
        if (instruction.PublishPayloadType is null)
        {
            return (correlationId, []);
        }

        var payload = InvokeSelector(
            instruction.PublishPayloadSelector ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    $"Compiled publish '{instruction.Path}' has no payload selector."),
            fiberState);
        return (correlationId, CoreWorkflowValueCodec.Serialize(payload, instruction.PublishPayloadType));
    }

    private CompiledBranchPlan ResolveBranch(
        StructuredExecutionState execution,
        FiberRecord fiber)
    {
        var scopeId = fiber.OwningScopeId ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Branch instruction has no owning scope.");
        var scope = execution.Scopes[scopeId];
        var scopePlan = plan.GetScope(scope.ScopePlanId);
        if (scopePlan.Kind == CompiledScopeKind.ForEach)
        {
            return scopePlan.Branches.Single();
        }

        var ordinal = scope.ChildFiberIds
            .Select((childId, index) => (childId, index))
            .Single(candidate => candidate.childId == fiber.Id)
            .index;
        return scopePlan.Branches.Single(candidate => candidate.Ordinal == ordinal);
    }

    private BranchTerminalTransition ReturnBranch(
        StructuredExecutionState execution,
        FiberRecord fiber)
    {
        var scopeId = fiber.OwningScopeId ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("BranchReturn was reached outside an execution scope.");
        var resultPayload = fiber.ResultPayload ?? ProjectBranchResultPayload(execution, fiber);
        var scope = execution.Scopes[scopeId];
        var scopePlan = plan.GetScope(scope.ScopePlanId);
        if (scope.Kind == CompiledScopeKind.ForEach)
        {
            var forEach = ScopeReducer.RecordForEachTerminal(
                execution,
                scopePlan,
                scopeId,
                fiber.Id,
                resultPayload,
                failure: null,
                maxConcurrentExecutionPathsPerInstance);
            return new BranchTerminalTransition(
                forEach.State,
                forEach.ScopeId,
                forEach.ScopeBecameJoinable);
        }

        var returned = ScopeReducer.RecordBranchReturn(execution, fiber, resultPayload);
        return new BranchTerminalTransition(
            returned.State,
            scopeId,
            returned.ScopeBecameJoinable);
    }

    private byte[] ProjectBranchResultPayload(
        StructuredExecutionState execution,
        FiberRecord fiber)
    {
        var branch = ResolveBranch(execution, fiber);
        var localState = codec.Deserialize(new StructuredSerializedValue(
            branch.Input.BranchStateType,
            branch.Input.BranchStateSchemaIdentity,
            fiber.LocalStatePayload ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Branch state payload is missing.")));
        var snapshot = StructuredInvocationCache.CreateBranchSnapshot(
            branch.Result.BranchStateType,
            localState ?? throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Branch state deserialized to null."));
        var result = InvokeSelector(branch.Result.Projector, snapshot);

        return BranchResultMaterializer.Serialize(result, branch.Result.ResultType, plan.CompilerOptions.MaxSerializedResultBytes);
    }

    private (StructuredExecutionState Execution, TState State) MergeAndResume(
        StructuredExecutionState execution,
        ExecutionScopeRecord scope,
        TState rootState)
    {
        var scopePlan = plan.GetScope(scope.ScopePlanId);
        var parent = execution.Fibers[scope.ParentFiberId];
        var parentState = ResolveFiberState(execution, parent, rootState);
        StructuredSerializedValue replacementPayload;
        if (scope.Kind == CompiledScopeKind.ForEach)
        {
            var runtime = scope.ForEach ??
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    "ForEach scope runtime state is missing.");
            replacementPayload = ScopeMergeAdapter.ExecuteForEach(
                scopePlan,
                parentState,
                runtime.Outcomes.Values.OrderBy(outcome => outcome.Index).ToArray());
        }
        else if (scope.Kind == CompiledScopeKind.WhenAllOutcomes)
        {
            var materializedOutcomes = scopePlan.Branches
                .OrderBy(branch => branch.Ordinal)
                .Select(branch =>
                {
                    var childId = scope.ChildFiberIds[branch.Ordinal];
                    var child = execution.Fibers[childId];
                    if (child.Failure is { } failure)
                    {
                        return new MaterializedBranchOutcome(branch.Id, Result: null, failure);
                    }

                    var payload = scope.CommittedResults[childId] ??
                        throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                            "Committed branch result payload is missing.");
                    return new MaterializedBranchOutcome(
                        branch.Id,
                        new StructuredSerializedValue(
                            branch.Result.ResultType,
                            branch.Result.ResultSchemaIdentity,
                            payload),
                        Failure: null);
                })
                .ToArray();
            replacementPayload = ScopeMergeAdapter.ExecuteOutcomes(
                scopePlan,
                parentState,
                materializedOutcomes);
        }
        else
        {
            var materializedResults = scopePlan.Branches
                .OrderBy(branch => branch.Ordinal)
                .Select(branch =>
                {
                    var childId = scope.ChildFiberIds[branch.Ordinal];
                    var payload = scope.CommittedResults[childId] ??
                        throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                            "Committed branch result payload is missing.");
                    return new MaterializedBranchResult(
                        branch.Id,
                        new StructuredSerializedValue(
                            branch.Result.ResultType,
                            branch.Result.ResultSchemaIdentity,
                            payload));
                })
                .ToArray();
            replacementPayload = ScopeMergeAdapter.Execute(
                scopePlan,
                parentState,
                materializedResults);
        }
        var replacement = codec.Deserialize(replacementPayload) ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException("Structured merge produced null parent state.");
        var nextRootState = rootState;
        if (scope.ParentFiberId == execution.RootFiberId)
        {
            if (replacement is not TState typedReplacement)
            {
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    $"Structured merge did not produce '{typeof(TState).FullName}'.");
            }

            nextRootState = typedReplacement;
        }

        var merging = ScopeReducer.BeginMerge(execution, scope.Id);
        var completed = ScopeReducer.CompleteMerge(
            plan,
            merging,
            scope.Id,
            replacementPayload.Payload);
        return (completed, nextRootState);
    }

    private DurableCheckpointPayload BuildEnvelope(
        DurableDriverContext context,
        StructuredExecutionState execution,
        TState state,
        IReadOnlyList<DurableOwnedObligationState> ownedObligations,
        DurableWorkflowOutputState? output = null,
        SerializedPayload? completionState = null,
        DurableSubscription[]? activation = null)
    {
        execution = ReconcileAdmission(execution);
        var envelope = DurableFiberEnvelopeMapper.ToEnvelope(
            execution,
            plan,
            completionState ?? context.Serializer.Serialize(state),
            ownedObligations,
            output,
            context.FiberEnvelope?.PlanBinding.ProtectedPolicyDigest ?? context.Aggregate.StartProtectedPolicyDigest) with
        {
            Subscriptions = activation ?? context.FiberEnvelope?.Subscriptions,
            ActivatingSubscriptions = activation is not null
        };
        var serialized = envelope.Serialize();
        if (serialized.Length > plan.CompilerOptions.MaxSerializedEnvelopeBytes)
        {
            throw new StructuredExecutionLimitException(
                StructuredExecutionLimitCodes.SerializedEnvelopeExceeded,
                $"Serialized durable execution envelope is {serialized.Length} bytes, exceeding the " +
                $"configured limit of {plan.CompilerOptions.MaxSerializedEnvelopeBytes} bytes.");
        }

        return new DurableCheckpointPayload
        {
            ContentType = DurableExecutionEnvelopeV2.ContentType,
            Payload = serialized
        };
    }

    private StructuredExecutionState ReconcileAdmission(StructuredExecutionState execution)
    {
        execution = ScopeReducer.ReconcileForEachAdmission(
            plan,
            execution,
            maxConcurrentExecutionPathsPerInstance);
        return FiberScheduler.ApplyPathCeiling(
            execution,
            maxConcurrentExecutionPathsPerInstance);
    }

    private static StructuredExecutionState CompleteStepTurn(
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction)
    {
        var advanced = MoveTo(execution, fiber, RequiredNext(instruction));
        return advanced with
        {
            Scheduler = FiberScheduler.CompleteTurn(
                advanced.Scheduler,
                fiber.Id,
                requeueSelected: true)
        };
    }

    private static StructuredExecutionState FailFiberAndAncestors(
        StructuredExecutionState execution,
        FiberRecord failedFiber,
        FiberFailure failure)
    {
        if (failedFiber.OwningScopeId is { } scopeId)
        {
            return ScopeReducer.RecordChildTerminals(
                execution,
                scopeId,
                [ChildTerminalOutcome.Failed(failedFiber.Id, failure)]).State;
        }

        var fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
        {
            [failedFiber.Id] = FiberReducer.Fail(failedFiber, failure)
        };
        return execution with
        {
            Fibers = fibers,
            Scheduler = FiberScheduler.RemoveRunnable(execution.Scheduler, [failedFiber.Id])
        };
    }

    private static StructuredExecutionState MoveTo(
        StructuredExecutionState execution,
        FiberRecord fiber,
        InstructionId target)
    {
        var fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
        {
            [fiber.Id] = fiber with { InstructionId = target }
        };
        return execution with { Fibers = fibers };
    }

    private bool IsTerminalPublicationTail(CompiledInstruction publication)
    {
        // Conservative proof for a straight-line tail. A branch, loop or new
        // scope can still reach a consumer, so never speculate across it.
        var current = publication;
        for (var remaining = plan.Instructions.Count; remaining > 0 && current.NextInstructionId is { } next; remaining--)
        {
            current = plan.GetInstruction(next);
            if (current.Kind is CompiledInstructionKind.End or CompiledInstructionKind.BranchReturn)
                return true;
            if (current.Kind is not (CompiledInstructionKind.Delay or CompiledInstructionKind.Publish))
                return false;
        }
        return false;
    }

    private static InstructionId RequiredNext(CompiledInstruction instruction)
    {
        return instruction.NextInstructionId ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled instruction '{instruction.Path}' has no continuation target.");
    }

    private static bool IsQuiescentRootRollover(
        StructuredExecutionState execution,
        FiberRecord selected,
        IReadOnlyList<DurableOwnedObligationState> ownedObligations,
        WaitId? consumedWaitId)
    {
        var hasActiveDescendants = execution.Fibers.Values.Any(fiber =>
                fiber.Id != selected.Id &&
                fiber.Phase is FiberPhase.Runnable or FiberPhase.Blocked) ||
            execution.Scopes.Values.Any(scope => scope.Phase is not (
                ExecutionScopePhase.Completed or
                ExecutionScopePhase.Failed or
                ExecutionScopePhase.Cancelled));
        return selected.Id == execution.RootFiberId &&
            selected.OwningScopeId is null &&
            !hasActiveDescendants &&
            ownedObligations.All(obligation => obligation.Kind switch
            {
                DurableOwnedObligationKind.PendingResume =>
                    consumedWaitId is not null && obligation.FiberId == selected.Id.Value &&
                    obligation.ObligationId == consumedWaitId.ToString(),
                DurableOwnedObligationKind.Resource =>
                    obligation.LeasePhase is nameof(DurableLeaseObligationPhase.CancelledBeforeGrant)
                        or nameof(DurableLeaseObligationPhase.Released),
                _ => false
            });
    }

    private static bool RootFailed(StructuredExecutionState execution)
    {
        return execution.Fibers[execution.RootFiberId].Phase == FiberPhase.Failed;
    }


    // Only diagnostic text is repaired. Inputs, identifiers and serialized workflow
    // data retain their normal strict validation and byte identity.
    private static string DiagnosticText(string value)
    {
        if (!value.Any(c => c == '\0' || char.IsSurrogate(c))) return value;
        var clean = new System.Text.StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
            clean.Append(rune.Value == 0 ? "\uFFFD" : rune.ToString());
        return clean.ToString();
    }

    private async Task<DurableSegmentResult> CommitInstructionFailureAsync(
        DurableDriverContext context,
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction,
        TState state,
        List<DurableOwnedObligationState> ownedObligations,
        StreamVersion currentVersion,
        WaitId? consumedWaitId,
        string code,
        string message,
        CancellationToken commitCancellationToken,
        StepOperationId? stepOperationId = null,
        int? stepAttemptNumber = null,
        bool beforeFirstCheckpoint = false,
        string? unhandledRootType = null)
    {
        // AC-626 pins the original root exception bytes. The committed failure
        // summary carries the public classification. Item and branch reducers
        // use the business code directly, including before the parent merges.
        if (string.IsNullOrWhiteSpace(message)) message = "The step failed without an exception message.";
        var legacyRoot = unhandledRootType is not null && fiber.OwningScopeId is null;
        var failure = FailureProvenance.Create(
            plan,
            execution,
            fiber,
            instruction,
            legacyRoot ? "WF-LEGACY-LIFECYCLE" : DiagnosticText(code),
            DiagnosticText(legacyRoot ? $"{unhandledRootType}: {message}" : message));
        if (FindActiveScopedLease(fiber, ownedObligations) is { } lease &&
            !NeedsQuarantine(lease) && context.Processor.UsesSerializedLeaseOwnership)
            return await BeginSettlementAsync(context, execution, fiber, state, ownedObligations,
                lease, currentVersion, consumedWaitId, HoldFailure(failure, legacyRoot), stepOperationId, stepAttemptNumber,
                commitCancellationToken).ConfigureAwait(false);
        return await PublishFailureAsync(context, execution, fiber, instruction, state, ownedObligations,
            currentVersion, consumedWaitId, failure, legacyRoot, stepOperationId, stepAttemptNumber,
            beforeFirstCheckpoint, commitCancellationToken).ConfigureAwait(false);
    }

    private async Task<DurableSegmentResult> PublishFailureAsync(
        DurableDriverContext context, StructuredExecutionState execution, FiberRecord fiber,
        CompiledInstruction instruction, TState state, List<DurableOwnedObligationState> ownedObligations,
        StreamVersion currentVersion, WaitId? consumedWaitId, FiberFailure failure, bool legacyRoot,
        StepOperationId? stepOperationId, int? stepAttemptNumber, bool beforeFirstCheckpoint,
        CancellationToken commitCancellationToken)
    {
        if (fiber.OwningScopeId is { } scopeId &&
            execution.Scopes[scopeId] is { Kind: CompiledScopeKind.ForEach } forEachScope)
        {
            execution = ScopeReducer.RecordForEachTerminal(
                execution,
                plan.GetScope(forEachScope.ScopePlanId),
                scopeId,
                fiber.Id,
                resultPayload: null,
                failure,
                maxConcurrentExecutionPathsPerInstance).State;
        }
        else
        {
            execution = FailFiberAndAncestors(execution, fiber, failure);
        }

        RemoveConsumedObligation(ownedObligations, consumedWaitId);
        var failedAt = context.TimeProvider.GetUtcNow();
        if (FindActiveScopedLease(fiber, ownedObligations) is { } lease && NeedsQuarantine(lease))
            Detach(ownedObligations, lease, failedAt);
        var cleanup = RemoveTerminalFiberObligations(
            execution,
            ownedObligations, failedAt);
        if (!RootFailed(execution))
        {
            var fiberFailed = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
                new DurableFiberFailedCommand(
                    CommandId.New(),
                    context.InstanceId,
                    failedAt,
                    instruction.Path,
                    $"{failure.Code}: {failure.Message}",
                    BuildEnvelope(context, execution, state, ownedObligations))
                {
                    ExpectedStreamVersion = currentVersion,
                    ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),
                    CancelWaitIds = cleanup.WaitIds,
                    CancelTimerIds = cleanup.TimerIds,
                    TerminalFiberIds = cleanup.TerminalFiberIds,
                    StepOperationId = stepOperationId,
                    StepAttemptNumber = stepAttemptNumber
                },
                commitCancellationToken)).ConfigureAwait(false);
            return fiberFailed.Outcome == DurableCommandOutcome.Committed
                ? DurableSegmentResult.Yielded
                : Conflict(fiberFailed);
        }

        var failedResult = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableStepFailedCommand(
                CommandId.New(),
                context.InstanceId,
                failedAt,
                instruction.Path,
                FailureSummary(failure, legacyRoot),
                beforeFirstCheckpoint ? null : BuildEnvelope(context, execution, state, ownedObligations))
            {
                ExpectedStreamVersion = currentVersion,
                ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),
                CancelWaitIds = cleanup.WaitIds,
                CancelTimerIds = cleanup.TimerIds,
                TerminalFiberIds = cleanup.TerminalFiberIds,
                StepOperationId = stepOperationId,
                StepAttemptNumber = stepAttemptNumber
            },
            commitCancellationToken)).ConfigureAwait(false);
        return failedResult.Outcome == DurableCommandOutcome.Committed
            ? DurableSegmentResult.Terminal
            : Conflict(failedResult);
    }

    private async Task<OwnedWaitRegistration> RegisterOwnedWaitAsync(
        DurableDriverContext context,
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction,
        TState state,
        List<DurableOwnedObligationState> ownedObligations,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        WaitMode mode,
        StreamVersion currentVersion,
        WaitId? consumedWaitId,
        CancellationToken cancellationToken)
    {
        // Observe route revisions before reading ownership. A competing registration on
        // another stream must invalidate our append even if our projection read was empty.
        var waitId = WaitId.Parse(Guid.CreateVersion7().ToString());
        var definitionId = context.Aggregate.DefinitionId ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                "A durable wait cannot be registered before its definition identity is available.");
        var subscription = instruction.Subscription is not { } declaration ? null :
            context.FiberEnvelope?.Subscriptions?.SingleOrDefault(s => s.Name == declaration.Name.Value &&
                s.BindingDigest == declaration.BindingDigest)
            ?? throw new InvalidDataException("The subscription is absent from the initialized workflow.");
        var inboxMatch = context.Processor.EventStore is IWorkflowInboxStore inboxStore
            ? await inboxStore.GetMatchSnapshotAsync(
                subscription is not null ? new InboxMatchRequest(context.InstanceId, definitionId, subscription.Name) : new InboxMatchRequest(
                    context.InstanceId,
                    definitionId,
                    eventContract.EventName,
                    eventContract.Version,
                    correlationId),
                cancellationToken).ConfigureAwait(false)
            : null;
        if (inboxMatch?.PendingEvent?.HandoffRetryNotBefore > context.TimeProvider.GetUtcNow())
            inboxMatch = inboxMatch with { PendingEvent = null };
        var conflict = subscription is not null ? WaitAdmission.Available : await CheckWaitRegistrationAsync(
            context,
            inboxMatch?.PendingEvent,
            currentVersion,
            execution,
            fiber,
            state,
            eventContract,
            correlationId,
            consumedWaitId,
            cancellationToken).ConfigureAwait(false);

        if (conflict == WaitAdmission.Reload)
            return new OwnedWaitRegistration(execution, currentVersion, false,
                new DurableSegmentResult(DurableSegmentOutcome.Conflict, "The instance advanced while registering its wait."));

        if (subscription is not null && inboxMatch?.PendingEvent is { } copy &&
            (copy.BindingDigest != subscription.BindingDigest || copy.Envelope is null || !subscription.Matches(copy.Envelope)))
            throw new InvalidDataException("The queued delivery differs from its subscription binding.");
        var schemaDigest = subscription is null && eventContract.BoundPayloadType is { } type ? WorkflowWireSchema.Digest(type) : null;
        // Reject a mismatched declaration before publishing the wait or changing the
        // accepted inbox entry. A workflow failure would poison unrelated pending input.
        var contracts = context.Processor.Definitions?.Contracts?.Set;
        if (conflict != WaitAdmission.Ambiguous)
        {
            if (schemaDigest is not null && inboxMatch?.PendingEvent?.Envelope is { } buffered &&
                (contracts is not null || buffered.PayloadSchemaDigest is not null) &&
                (buffered.PayloadSchemaDigest != schemaDigest || buffered.Payload is not { Length: > 0 } ||
                    buffered.PayloadContentType != JsonWorkflowPayloadSerializer.JsonContentType))
                throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    "The buffered event does not match the selected wait's wire schema.");
        }

        if (conflict == WaitAdmission.Ambiguous)
        {
            var error = global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.AmbiguousWait(
                definitionId, eventContract, correlationId);
            // Reject the route only after the failure decision is durable at
            // this position. A blocked close can still delay terminal publication.
            DurableSegmentResult result;
            if (fiber.OwningScopeId is not null)
            {
                result = await RejectRegistrationAsync(context, execution, fiber, state, ownedObligations,
                    currentVersion, consumedWaitId, $"{error.Code}: {error.Message}", cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                result = await CommitInstructionFailureAsync(
                    context, execution, fiber, instruction, state, ownedObligations, currentVersion,
                    consumedWaitId, error.Code, error.Message, cancellationToken).ConfigureAwait(false);
            }
            return new OwnedWaitRegistration(execution, currentVersion, false,
                result.Outcome == DurableSegmentOutcome.Conflict ? result : result with { StartRejection = error });
        }

        var advanced = ClearResume(fiber) with
        {
            InstructionId = RequiredNext(instruction)
        };
        var blocked = FiberReducer.Block(
            advanced,
            FiberBlockedReason.Wait,
            waitId.ToString());
        execution = execution with
        {
            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
            {
                [fiber.Id] = blocked
            },
            Scheduler = FiberScheduler.RemoveRunnable(execution.Scheduler, [fiber.Id])
        };
        RemoveConsumedObligation(ownedObligations, consumedWaitId);
        ContractMismatch? mismatch = null;
        using var registration = subscription is null ? contracts?.PrepareWait(eventContract, out mismatch) : null;
        if (mismatch is not null)
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(mismatch.Diagnostic);
        var waitSequence = AllocateRegistrationSequence(ref execution);
        var waitOwner = new DurableOwnedObligationState
        {
            Kind = DurableOwnedObligationKind.Wait,
            ObligationId = waitId.ToString(),
            FiberId = fiber.Id.Value,
            ScopeId = fiber.OwningScopeId?.Value,
            InstructionId = instruction.Id.Value,
            AuthoredPath = instruction.Path,
            SubscriptionBindingDigest = subscription?.BindingDigest,
            PayloadTypeBinding = subscription?.BindingDigest ?? global::OrcaCore.Internal.ResumedPayloadBinding.For(eventContract),
            PayloadSchemaDigest = schemaDigest,
            SelectedEventName = instruction.Kind == CompiledInstructionKind.Step ? eventContract.EventName.Value : null,
            SelectedEventVersion = instruction.Kind == CompiledInstructionKind.Step ? eventContract.Version.Value : null,
            SelectedSignalOnly = instruction.Kind == CompiledInstructionKind.Step ? eventContract.BoundPayloadType is null : null,
            RegistrationSequence = waitSequence
        };
        var proof = DurableWaitPayloadProof.Digest(context.InstanceId, plan.Fingerprint, plan.Contracts.Digest,
            plan.FormatVersion, plan.CompilerProfileId, waitOwner, advanced.InstructionId.Value,
            subscription?.Name ?? eventContract.EventName.Value, subscription is null ? eventContract.Version.Value : 1, subscription);
        // A control-only host cannot inspect the application plan. Capture the
        // structural proof while the exact lease and wait are both being committed.
        var lease = FindActiveScopedLease(fiber, ownedObligations);
        ownedObligations.Add(waitOwner with
        {
            WaitProofDigest = proof,
            WaitOnlyLeaseDigest = lease?.AuthoredPath is { } path && lease.ScopeId == waitOwner.ScopeId &&
                IsWaitOnlyBody(path, waitOwner, advanced.InstructionId.Value)
                    ? DurableWaitPayloadProof.LeaseDigest(lease, proof) : null
        });
        var timeoutTimerId = instruction.WaitTimeout is not null ? TimerId.New() : (TimerId?)null;
        var now = context.TimeProvider.GetUtcNow();
        var registered = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableWaitRegisteredCommand(
                CommandId.New(),
                context.InstanceId,
                now,
                waitId,
                subscription?.Name ?? eventContract.EventName.Value,
                subscription is null ? correlationId : CorrelationId.Create(waitId.ToString()),
                mode,
                fiber.OwningScopeId?.Value)
            {
                Subscription = subscription,
                EventContractVersion = subscription is null ? eventContract.Version.Value : 1,
                WaitSequence = waitSequence,
                FiberId = fiber.Id,
                ScopeId = fiber.OwningScopeId,
                TimeoutTimerId = timeoutTimerId,
                TimeoutFireAt = instruction.WaitTimeout is { } timeout
                    ? now.Add(timeout)
                    : null,
                Envelope = BuildEnvelope(context, execution, state, ownedObligations),
                ExpectedStreamVersion = currentVersion,
                ConsumedResumeWaitIds = ConsumedWaitIds(consumedWaitId),
                InboxMatch = inboxMatch,
                WaitContract = registration is null ? null : new WorkflowCatalogEntry(registration.Key, registration.Canonical)
            },
            cancellationToken)).ConfigureAwait(false);
        if (registered.Outcome == DurableCommandOutcome.Committed) registration?.Commit();
        return new OwnedWaitRegistration(execution, registered.StreamVersion, inboxMatch?.PendingEvent is not null,
            registered.Outcome == DurableCommandOutcome.Committed ? null : Conflict(registered));
    }

    private enum WaitAdmission { Available, Reload, Ambiguous }

    private async Task<WaitAdmission> CheckWaitRegistrationAsync(
        DurableDriverContext context,
        InboxRecord? pending,
        StreamVersion currentVersion,
        StructuredExecutionState execution,
        FiberRecord fiber,
        TState state,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        WaitId? consumedWaitId,
        CancellationToken cancellationToken)
    {
        var definitionId = context.Aggregate.DefinitionId ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                "A durable wait cannot be registered before its definition identity is available.");
        var siblingConflict = execution.Fibers.Values
            .Where(candidate => candidate.Id != fiber.Id && candidate.Phase == FiberPhase.Runnable)
            .Select(candidate => (Fiber: candidate, Instruction: plan.GetInstruction(candidate.InstructionId)))
            .Where(candidate =>
                candidate.Instruction.Kind == CompiledInstructionKind.Wait &&
                candidate.Instruction.EventContract is not null &&
                candidate.Instruction.Operation is not null)
            .Any(candidate =>
                candidate.Instruction.EventContract!.Equals(eventContract) &&
                ResolveWaitCorrelation(execution, candidate.Fiber, state, candidate.Instruction)
                    .Equals(correlationId));
        if (siblingConflict)
        {
            return WaitAdmission.Ambiguous;
        }

        // A buffered per-instance copy is matched in the registration append itself.
        // It never owns an active correlation route. Sibling ambiguity still fails above.
        if (pending is { Envelope: not null, Route.Kind: InboxRouteKinds.DefinitionFanoutTarget } &&
            context.InstanceId.Equals(pending.Route.InstanceId))
        {
            return WaitAdmission.Available;
        }

        if (context.Processor.EventStore is not IWorkflowProjectionStore projectionStore)
        {
            return WaitAdmission.Available;
        }

        var candidates = await projectionStore.FindActiveWaitsAsync(
            definitionId,
            eventContract.EventName,
            eventContract.Version,
            correlationId,
            cancellationToken).ConfigureAwait(false);
        var existingConflict = candidates.Any(snapshot =>
            !snapshot.InstanceId.Equals(context.InstanceId) ||
            snapshot.ActiveWaits.Any(wait =>
                string.Equals(wait.EventName, eventContract.EventName.Value, StringComparison.Ordinal) &&
                wait.EventContractVersion == eventContract.Version.Value &&
                wait.CorrelationId.Equals(correlationId) &&
                (consumedWaitId is null || !wait.WaitId.Equals(consumedWaitId))));
        if (!existingConflict)
        {
            return WaitAdmission.Available;
        }

        // Another driver can commit this same wait between our load and the projection
        // query. Only an advanced owner stream justifies reloading the execution.
        if (candidates.All(snapshot => snapshot.InstanceId.Equals(context.InstanceId)))
        {
            var latest = await ReloadAggregateAsync(context, cancellationToken).ConfigureAwait(false);
            if (latest.StreamVersion.Value > currentVersion.Value)
            {
                return WaitAdmission.Reload;
            }
        }

        return WaitAdmission.Ambiguous;
    }

    private static StructuredExecutionState ReconcilePendingResumes(
        StructuredExecutionState execution,
        IList<DurableOwnedObligationState> ownedObligations,
        IReadOnlyList<DurablePendingResume> pendingResumes)
    {
        var pendingByWaitId = pendingResumes.ToDictionary(
            pending => pending.WaitId.ToString(),
            StringComparer.Ordinal);
        var fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers);
        var resumed = new List<FiberId>();
        for (var index = 0; index < ownedObligations.Count; index++)
        {
            var obligation = ownedObligations[index];
            if (obligation.Kind is not (
                    DurableOwnedObligationKind.Wait or
                    DurableOwnedObligationKind.PendingResume or
                    DurableOwnedObligationKind.Resource) ||
                !pendingByWaitId.ContainsKey(obligation.ObligationId))
            {
                continue;
            }

            var fiberId = new FiberId(obligation.FiberId);
            if (!fibers.TryGetValue(fiberId, out var fiber) ||
                fiber.Phase != FiberPhase.Blocked ||
                fiber.Blocked?.ObligationId != obligation.ObligationId)
            {
                continue;
            }

            fibers[fiberId] = FiberReducer.Resume(fiber) with
            {
                // A pool notification is consumed by acquisition, independently
                // of an authored event carried through a queued lease.
                ResumeFromWaitId = obligation.Kind == DurableOwnedObligationKind.Resource
                    ? fiber.ResumeFromWaitId : obligation.ObligationId
            };
            ownedObligations[index] = obligation.ProtectionToken is not null
                ? obligation
                : obligation with { Kind = DurableOwnedObligationKind.PendingResume };
            resumed.Add(fiberId);
        }

        var resumedDistinct = resumed.Distinct().ToArray();
        return resumedDistinct.Length == 0
            ? execution
            : execution with
            {
                Fibers = fibers,
                Scheduler = FiberScheduler.EnqueueResumed(execution.Scheduler, resumedDistinct)
            };
    }

    private static StructuredExecutionState RecoverCommittedSuspensions(
        StructuredExecutionState execution,
        IList<DurableOwnedObligationState> ownedObligations,
        DurableWorkflowAggregate aggregate,
        CompiledWorkflowPlan plan,
        out bool recovered,
        out bool activatedScopedGrant)
    {
        activatedScopedGrant = false;
        var fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers);
        var resumed = new List<FiberId>();
        recovered = false;
        for (var index = ownedObligations.Count - 1; index >= 0; index--)
        {
            var obligation = ownedObligations[index];
            var isCommittedResourceGrant = obligation.Kind == DurableOwnedObligationKind.Resource &&
                !aggregate.WaitState.HasWait(WaitId.Parse(obligation.ObligationId));
            var isFiredTimer = obligation.Kind == DurableOwnedObligationKind.Timer &&
                aggregate.TimerState.FindActive(new TimerId(Guid.Parse(obligation.ObligationId))) is null;
            if (!isCommittedResourceGrant && !isFiredTimer)
            {
                continue;
            }

            var fiberId = new FiberId(obligation.FiberId);
            if (!fibers.TryGetValue(fiberId, out var fiber) ||
                fiber.Phase != FiberPhase.Blocked ||
                fiber.Blocked is not { } blocked ||
                (isFiredTimer && blocked.Reason is not (
                    FiberBlockedReason.Timer or FiberBlockedReason.Retry)) ||
                (isCommittedResourceGrant && blocked.Reason != FiberBlockedReason.Resource) ||
                blocked.ObligationId != obligation.ObligationId)
            {
                continue;
            }

            var nextInstruction = fiber.InstructionId;
            if (isCommittedResourceGrant && obligation.ProtectionToken is not null)
            {
                // A vanished wait is only a wake. Recover the lexical scope from the
                // acquisition event, or re-run the same acquire before admitting its body.
                var tickets = CommittedLeaseTickets(aggregate, obligation.HolderKey!);
                if (tickets.Length != 0)
                {
                    activatedScopedGrant = true;
                    ownedObligations[index] = ActivateLease(obligation, tickets);
                    nextInstruction = RequiredNext(plan.GetInstruction(fiber.InstructionId));
                }
            }
            else
            {
                ownedObligations.RemoveAt(index);
                if (blocked.Reason != FiberBlockedReason.Retry)
                {
                    nextInstruction = RequiredNext(plan.GetInstruction(fiber.InstructionId));
                }
            }

            fibers[fiberId] = FiberReducer.Resume(fiber) with
            {
                InstructionId = nextInstruction,
                RetryNotBefore = blocked.Reason == FiberBlockedReason.Retry ? fiber.RetryNotBefore : null
            };
            resumed.Add(fiberId);
            recovered = true;
        }

        return recovered
            ? execution with
            {
                Fibers = fibers,
                Scheduler = FiberScheduler.EnqueueResumed(execution.Scheduler, resumed)
            }
            : execution;
    }

    private sealed record OwnedWaitRegistration(
        StructuredExecutionState Execution,
        StreamVersion StreamVersion,
        bool MatchedPendingEvent,
        DurableSegmentResult? Stop);

    private sealed record PolicyExecutedStep(
        StructuredExecutionState Execution,
        FiberRecord Fiber,
        TState State,
        StepResult Result,
        bool OperatorCancelled,
        SerializedPayload? CompletionState = null,
        bool AdmissionRetired = false, bool WorkflowExpired = false, bool StepExpired = false);

    private static async ValueTask AuthorizePreparedStepAsync(DurableLocalBudget.Visit? local,
        Func<ValueTask<bool>>? authorizeEntry,
        DateTimeOffset? expires, DurablePolicyWinnerSelector? decision, CancellationToken cancellationToken)
    {
        if (authorizeEntry is null) return;
        bool authorized;
        try { authorized = await authorizeEntry().ConfigureAwait(false); }
        catch (Exception error) { throw new AdmissionValidationException(error); }
        if (!authorized) throw new AdmissionRetiredException();
        cancellationToken.ThrowIfCancellationRequested();
        if (expires is { } deadline && decision is not null &&
            deadline <= await decision.ReadTimeAsync().ConfigureAwait(false))
            throw new AdmissionDeadlineExpiredException();
        // Both the entry check and final clock read can suspend past policy expiry.
        if (local is not null && !local.TryEnter()) throw new AdmissionRetiredException();
    }
    private sealed class AdmissionRetiredException : Exception;
    private sealed class AdmissionDeadlineExpiredException : Exception;
    private sealed class AdmissionValidationException(Exception error) : Exception("Entry ownership revalidation failed.", error);

}
