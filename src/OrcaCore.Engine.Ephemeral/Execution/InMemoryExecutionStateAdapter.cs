using System.Collections;
using System.Reflection;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Building;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using OrcaCore.Core.Execution;
using OrcaCore.Core.Internal;
using OrcaCore.Core.Lifecycle;
using OrcaCore.Engine.Ephemeral.Diagnostics;
using OrcaCore.Engine.Ephemeral.Governance;
using OrcaCore.Engine.Ephemeral.Timers;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal sealed partial class InMemoryExecutionStateAdapter<TState>(
    TimeProvider timeProvider,
    SuspensionScheduler<TState> suspensionScheduler,
    ResourceGovernanceCoordinator governance,
    YieldContinuationScheduler yieldContinuationScheduler,
    Action<EphemeralWorkflowInstanceSnapshot> onSnapshotCommitted,
    EphemeralWorkflowEngineOptions options,
    IServiceProvider? serviceProvider,
    WorkflowContractSet? contracts = null)
{
    private StructuredEphemeralValueCodec codec = null!;
    private readonly Dictionary<FiberId, EventEnvelope> resumedEvents = [];
    private readonly Dictionary<EventName, CorrelationId?> filters = [];
    private readonly Dictionary<FiberId, GovernanceLease> grantedStepLeases = [];
    private readonly Dictionary<FiberId, RuntimeWaitRecord> waitsByFiber = [];
    private readonly Dictionary<FiberId, RuntimeTimerRecord> timersByFiber = [];
    private WorkflowInstance<TState>? activeInstance;
    private CompiledWorkflowPlan? activePlan;
    private StructuredExecutionState? activeExecution;
    private long irreversibleProgress;
    private ScheduledTimer? workflowAlarm;

    internal async Task<WorkflowInstance<TState>> RunAsync<TInput>(
        WorkflowDefinition<TState> definition,
        TInput input,
        InstanceId instanceId,
        Action<WorkflowInstance<TState>> onInitialized,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(onInitialized);

        if (options.MaxConcurrentExecutionPathsPerInstance <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxConcurrentExecutionPathsPerInstance,
                "MaxConcurrentExecutionPathsPerInstance must be positive.");
        }

        var plan = definition.CompiledPlan;
        var init = plan.Instructions[0];
        TState initialState;
        try
        {
            initialState = init.CreateInitialState<TState>(input);
            // A single failed selector aborts Init before any routing key becomes visible.
            foreach (var subscription in plan.Subscriptions)
                filters.Add(subscription.Name, subscription.Resolve(initialState));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Workflow definition '{definition.DefinitionId}' Init failed while creating state.",
                exception);
        }

        var instance = new WorkflowInstance<TState>(
            instanceId,
            definition.DefinitionId,
            definition.DefinitionVersion,
            initialState,
            timeProvider.GetUtcNow(),
            options.MaxPendingEventsPerInstance,
            options.MaxConsumedEventIdsPerInstance,
            options.MaxLifecycleEventsPerInstance);
        instance.Lifetime.WorkflowDeadline = plan.WorkflowTimeout is { } limit ? instance.CreatedAt.Add(limit) : null;
        onInitialized(instance);
        instance.Subscriptions?.Activate(instance, definition.DefinitionId, plan.Subscriptions, filters);
        onSnapshotCommitted(instance.ToSnapshot());

        activeInstance = instance;
        activePlan = plan;
        codec = new StructuredEphemeralValueCodec();
        activeExecution = StructuredExecutionState.Create(
            instanceId,
            generation: 0,
            activePlan.Instructions[0].Id);
        if (activePlan.WorkflowTimeout is { } workflowTimeout)
        {
            workflowAlarm = suspensionScheduler.RegisterWorkflowDeadline(
                instance,
                instance.CreatedAt.Add(workflowTimeout));
        }

        using var executionCancellation = instance.CreateLinkedExecutionToken(cancellationToken);
        try { await RunUntilBoundaryAsync(executionCancellation.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested &&
            instance.Lifetime.IsStoppingCancellation(error, executionCancellation.Token))
        {
            throw new global::OrcaCore.Hosting.EphemeralHostStoppingException();
        }
        return instance;
    }

    private async Task RunUntilBoundaryAsync(CancellationToken cancellationToken)
    {
        var instance = activeInstance ??
            throw new InvalidOperationException("The structured execution instance is not initialized.");
        var plan = activePlan ??
            throw new InvalidOperationException("The structured execution plan is not initialized.");
        DateTimeOffset? workflowDeadline = plan.WorkflowTimeout is { } lifetime ? instance.CreatedAt.Add(lifetime) : null;
        var quantumBudget = new FiberQuantumBudget(
            Math.Min(64, plan.CompilerOptions.MaxInternalInstructionsPerQuantum));
        while (true)
        {
            await yieldContinuationScheduler.CheckpointAsync(instance).ConfigureAwait(false);
            if (instance.Lifetime.IsTerminal) return;
            instance.Lifetime.RequireExecution();
            cancellationToken.ThrowIfCancellationRequested();
            // The accepted request is authoritative before asynchronous linked-token callbacks run.
            if (instance.IsCancellationRequested) return;
            if (LifecycleMachine.TerminalStatuses.Contains(instance.Status))
            {
                return;
            }

            if (workflowDeadline is { } deadline && timeProvider.GetUtcNow() >= deadline)
            {
                instance.Timeout(deadline, timeProvider.GetUtcNow());
                return;
            }

            var execution = ScopeReducer.ReconcileForEachAdmission(
                plan,
                activeExecution ?? throw new InvalidOperationException(
                    "The structured execution state is not initialized."),
                options.MaxConcurrentExecutionPathsPerInstance);
            execution = FiberScheduler.ApplyPathCeiling(
                execution,
                options.MaxConcurrentExecutionPathsPerInstance);
            activeExecution = execution;
            var selected = FiberScheduler.SelectNext(execution.Scheduler);
            if (selected is null)
            {
                ApplyDerivedStatus(execution, instance);
                var joinable = execution.Scopes.Values
                    .Where(scope => scope.Phase == ExecutionScopePhase.Joinable)
                    .OrderBy(scope => scope.Id.Value, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (joinable is null)
                {
                    var failedScope = execution.Scopes.Values
                        .Where(scope => scope.Phase == ExecutionScopePhase.Failed)
                        .OrderBy(scope => scope.Id.Value, StringComparer.Ordinal)
                        .FirstOrDefault();
                    if (failedScope is not null)
                    {
                        FailScope(execution, failedScope, instance);
                        return;
                    }

                    if (execution.Fibers.Values.Any(fiber => fiber.Phase == FiberPhase.Blocked))
                    {
                        return;
                    }

                    throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                        "Structured ephemeral execution has no runnable, blocked, or joinable work.");
                }

                activeExecution = await MergeAndResumeAsync(plan, execution, joinable, instance).ConfigureAwait(false);
                if (!LifecycleMachine.TerminalStatuses.Contains(instance.Status))
                {
                    ApplyDerivedStatus(activeExecution, instance);
                }

                quantumBudget.EndTurn();
                continue;
            }

            var fiber = execution.Fibers[selected.Value];
            var instruction = plan.GetInstruction(fiber.InstructionId);
            if (quantumBudget.ShouldRotate(fiber.Id, instruction.Kind))
            {
                activeExecution = await RotateFiberQuantumAsync(
                    execution,
                    fiber,
                    instruction,
                    instance).ConfigureAwait(false);
                quantumBudget.EndTurn();
                continue;
            }
            quantumBudget.Record(fiber.Id, instruction.Kind);
            if (instruction.Kind == CompiledInstructionKind.Step)
            {
                quantumBudget.EndTurn();
            }
            switch (instruction.Kind)
            {
                case CompiledInstructionKind.Init:
                    activeExecution = Advance(plan, execution, fiber, instruction);
                    break;
                case CompiledInstructionKind.Wait:
                {
                    if ((instruction.Operation is null && instruction.Subscription is null) || instruction.EventContract is null)
                    {
                        throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                            $"Compiled wait '{instruction.Path}' has no typed executable binding.");
                    }

                    try
                    {
                        var correlation = instruction.Subscription is { } subscription
                            ? filters[subscription.Name]
                            : await EvaluateAsync(instance, copy =>
                                ResolveWaitCorrelation(plan, execution, fiber, copy, instruction)).ConfigureAwait(false);
                        if (instance.Lifetime.IsTerminal) return;
                        activeExecution = await RegisterFiberWaitAsync(
                            plan,
                            execution,
                            fiber,
                            instruction,
                            instance,
                            instruction.EventContract,
                            correlation,
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not (OperationCanceledException or AmbiguousWaitRegistrationException))
                    {
                        FailExecutionBoundary(execution, fiber, instruction, instance, exception);
                        return;
                    }

                    break;
                }
                case CompiledInstructionKind.Delay:
                {
                    var duration = instruction.DelayDuration ??
                        throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                            $"Compiled delay '{instruction.Path}' has no duration.");
                    activeExecution = RegisterFiberDelay(
                        plan,
                        execution,
                        fiber,
                        instruction,
                        instance,
                        duration);
                    break;
                }
                case CompiledInstructionKind.Step:
                {
                    var step = await ExecuteStepAsync(
                        plan,
                        execution,
                        fiber,
                        instruction,
                        instance,
                        cancellationToken).ConfigureAwait(false);
                    activeExecution = step.State;
                    if (step.InstanceTerminated)
                    {
                        return;
                    }

                    break;
                }
                case CompiledInstructionKind.If:
                case CompiledInstructionKind.LoopCheck:
                {
                    if (instruction.Operation is not { } condition)
                    {
                        throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                            $"Compiled condition '{instruction.Path}' has no typed executable binding.");
                    }

                    try
                    {
                        var matched = await EvaluateAsync(instance, copy =>
                            StructuredInvocationCache.Invoke(condition, ResolveFiberState(plan, execution, fiber, copy)) as bool? ??
                            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                                $"Compiled condition '{instruction.Path}' did not return a Boolean value.")).ConfigureAwait(false);
                        if (instance.Lifetime.IsTerminal) return;
                        var target = matched
                            ? instruction.NextInstructionId
                            : instruction.AlternateInstructionId;
                        activeExecution = MoveTo(execution, fiber, target, instruction);
                    }
                    catch (TargetInvocationException error)
                    {
                        FailExecutionBoundary(execution, fiber, instruction, instance, error);
                        return;
                    }
                    break;
                }
                case CompiledInstructionKind.IfJoin:
                case CompiledInstructionKind.LoopBack:
                case CompiledInstructionKind.LoopExit:
                    activeExecution = Advance(plan, execution, fiber, instruction);
                    break;
                case CompiledInstructionKind.StartScope:
                    try
                    {
                        var started = await EvaluateAsync(instance,
                            copy => StartScope(plan, execution, fiber, instruction, copy)).ConfigureAwait(false);
                        if (instance.Lifetime.IsTerminal) return;
                        activeExecution = started;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        FailExecutionBoundary(execution, fiber, instruction, instance, exception);
                        return;
                    }

                    break;
                case CompiledInstructionKind.BranchReturn:
                {
                    if (!await HandleBranchReturnAsync(plan, execution, fiber, instance).ConfigureAwait(false))
                    {
                        return;
                    }

                    break;
                }
                case CompiledInstructionKind.End:
                {
                    if (instance.HasUnresolvedRuntimeWork)
                    {
                        FailExecutionBoundary(
                            execution,
                            fiber,
                            instruction,
                            instance,
                            new WorkflowLifecycleException(
                                "Workflow cannot complete with unresolved runtime work."));
                        return;
                    }

                    StructuredSerializedValue? output = null;
                    string? outcomeName;
                    try
                    {
                        (output, outcomeName) = await EvaluateAsync(instance, copy =>
                        {
                            StructuredSerializedValue? projectedOutput = null;
                            if (instruction.OutputSelector is { } outputSelector &&
                                instruction.OutputType is { } outputType &&
                                instruction.OutputSchemaIdentity is { } outputSchemaIdentity)
                            {
                                var projected = StructuredInvocationCache.Invoke(outputSelector, copy);
                                projectedOutput = codec.Serialize(projected, outputType, outputSchemaIdentity);
                            }
                            return (projectedOutput, instruction.ResolveOutcome(copy));
                        }).ConfigureAwait(false);
                        if (instance.Lifetime.IsTerminal) return;
                    }
                    catch (TargetInvocationException error)
                    {
                        FailExecutionBoundary(execution, fiber, instruction, instance, error);
                        return;
                    }
                    var completed = FiberReducer.Complete(fiber);
                    var fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
                    {
                        [fiber.Id] = completed
                    };
                    activeExecution = execution with
                    {
                        Fibers = fibers,
                        Scheduler = FiberScheduler.RemoveRunnable(execution.Scheduler, [fiber.Id])
                    };
                    CancelAllStructuredWaits();
                    WorkflowLifecycleTransition.FireOrThrow(instance, LifecycleTrigger.Complete);
                    instance.Complete(outcomeName, timeProvider.GetUtcNow(), output);
                    return;
                }
                default:
                    throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                        $"Structured ephemeral instruction '{instruction.Kind}' at '{instruction.Path}' " +
                        "is not implemented by the in-memory Adapter.");
            }

            var boundaryExecution = ScopeReducer.ReconcileForEachAdmission(
                plan,
                activeExecution ?? throw new InvalidOperationException(
                    "The structured execution state is not initialized."),
                options.MaxConcurrentExecutionPathsPerInstance);
            boundaryExecution = FiberScheduler.ApplyPathCeiling(
                boundaryExecution,
                options.MaxConcurrentExecutionPathsPerInstance);
            activeExecution = boundaryExecution;
            if (!LifecycleMachine.TerminalStatuses.Contains(instance.Status) &&
                instruction.Kind is
                    CompiledInstructionKind.Wait or
                    CompiledInstructionKind.Delay or
                    CompiledInstructionKind.Step or
                    CompiledInstructionKind.StartScope or
                    CompiledInstructionKind.BranchReturn &&
                (instance.Status == global::OrcaCore.WorkflowInstanceStatus.Waiting ||
                    boundaryExecution.Scheduler.RunnableFiberIds.Count == 0))
            {
                ApplyDerivedStatus(boundaryExecution, instance);
            }
        }
    }

    private void ApplyDerivedStatus(
        StructuredExecutionState execution,
        WorkflowInstance<TState> instance)
    {
        var derived = ExecutionStatusDeriver.Derive(WorkflowExecutionMode.Ephemeral, execution);
        if (derived.Failure is { } failure)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException($"{failure.Code}: {failure.Message}");
        }

        if (derived.Status is global::OrcaCore.WorkflowInstanceStatus.Running or global::OrcaCore.WorkflowInstanceStatus.Waiting)
        {
            instance.ApplyStructuredStatus(derived.Status.Value, timeProvider.GetUtcNow());
        }
    }

    private async ValueTask<StepTransition> ExecuteStepAsync(
        CompiledWorkflowPlan plan,
        StructuredExecutionState state,
        FiberRecord fiber,
        CompiledInstruction instruction,
        WorkflowInstance<TState> instance,
        CancellationToken cancellationToken)
    {
        StepResult result;
        Exception? originalStepFailure = null;
        var updatedFiber = fiber;
        if (!grantedStepLeases.Remove(fiber.Id, out var governanceLease) &&
            !(instruction.Policy.Resource is { } binding
                ? governance.Budget(binding).TryAcquire(binding.WorkloadClass, out governanceLease)
                : governance.TryEnterStep(instruction.StepType, instruction.Policy.TransientPoolKey, out governanceLease)))
        {
            return BlockForResourceGrant(state, fiber, instruction, instance);
        }

        await using var ownedGovernanceLease = governanceLease;
        if (fiber.RetryNotBefore is { } retryAt && timeProvider.GetUtcNow() < retryAt)
            return BlockUntilRetry(state, fiber, instruction, instance, retryAt);

        if (instruction.Policy.Resource is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ownedGovernanceLease.Authorize())
                return BlockForResourceGrant(state, fiber, instruction, instance);
        }
        irreversibleProgress++;
        var resumedEvent = resumedEvents.Remove(fiber.Id, out var envelope) ? envelope : null;
        var timedOut = 0;
        using var timeoutCancellation = instance.Lifetime.CreateCancellationScope(cancellationToken);
        var now = timeProvider.GetUtcNow();
        DateTimeOffset? workflowDeadline = plan.WorkflowTimeout is { } limit ? instance.CreatedAt.Add(limit) : null;
        var expires = ExecutionDeadline.Earliest(workflowDeadline,
            instruction.Policy.Timeout is { } duration ? now.Add(duration) : null);
        var decision = expires is { } deadline
            ? new StepAttemptDecision(timeProvider, deadline, () =>
            {
                Interlocked.Exchange(ref timedOut, 1);
                _ = timeoutCancellation.CancelAsync();
            }, () => instance.IsCancellationRequested, workflowDeadline)
            : null;
        ITimer? timeoutTimer = null;
        using var ownedTimeoutTimer = expires.HasValue && expires != workflowDeadline
            ? timeoutTimer = timeProvider.CreateTimer(
                _ =>
                {
                    if (!instance.Lifetime.TryEnterCallback(out var callback)) return;
                    using var callbackOwnership = callback;
                    using var sourceOwnership = timeoutCancellation.TryOwn();
                    if (sourceOwnership is null) return;
                    if (decision!.OnTimer() is { } remaining)
                    {
                        // Timers may arrive before the absolute deadline, including after
                        // a wall-clock adjustment. Keep a wake scheduled for the remainder.
                        try { timeoutTimer!.Change(ExecutionDeadline.NextWake(remaining), Timeout.InfiniteTimeSpan); }
                        catch (ObjectDisposedException) { /* The result settled concurrently. */ }
                    }
                },
                null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan)
            : null;
        if (ownedTimeoutTimer is not null && expires is { } due)
            ownedTimeoutTimer.Change(ExecutionDeadline.NextWake(due - timeProvider.GetUtcNow()), Timeout.InfiniteTimeSpan);
        var executionToken = timeoutCancellation.Token;
        Task<TResult> ObserveAsync<TResult>(Func<Task<TResult>> operation)
        {
            // Both lifetime leases are already held. Synchronous prefixes, including
            // untimed ones, must leave the reader free for control turns.
            return Task.Run(async () =>
            {
                // A busy scheduler may dispatch after the deadline won.
                if (instance.IsCancellationRequested || instance.Lifetime.IsTerminal ||
                    decision is not null && decision.OnTimer() is null) return default!;
                executionToken.ThrowIfCancellationRequested();
                using var author = new AuthoredInvocation(instance.Lifetime);
                return decision is null
                    ? await operation().ConfigureAwait(false)
                    : await decision.ObserveAsync(operation).ConfigureAwait(false);
            }, CancellationToken.None);
        }
        async Task<bool> AcceptResultAsync(Task physical)
        {
            var elected = decision?.WaitForResultAsync(physical);
            await ObserveUntilDeadlineAsync(instance, elected ?? physical).ConfigureAwait(false);
            if (!instance.Lifetime.IsTerminal && elected is { IsCompletedSuccessfully: true, Result: true })
                await ObserveUntilDeadlineAsync(instance, physical).ConfigureAwait(false);
            if (instance.Lifetime.IsTerminal)
            {
                _ = timeoutCancellation.CancelAsync();
                if (elected is not null) _ = ObserveLateAsync(elected);
                instance.Lifetime.ObserveFencedInvocation(physical, executionToken);
                return false;
            }
            if (instance.IsCancellationRequested)
            {
                // A previously elected step timeout leaves a fenced residual body.
                // Once cancellation wins, only the workflow alarm can end live rollback.
                var at = timeProvider.GetUtcNow();
                onSnapshotCommitted(workflowDeadline is { } dueAt && at >= dueAt
                    ? instance.Timeout(dueAt, at)
                    : instance.Cancel(at));
                if (elected is not null) _ = ObserveLateAsync(elected);
                _ = ObserveLateAsync(physical);
                return false;
            }
            return elected is null || await elected.ConfigureAwait(false);
        }

        var maxAttempts = instruction.Policy.Retry?.MaxAttempts ?? 1;
        var attempt = checked(updatedFiber.RetryAttempt + 1);
        var operationId = StepOperationId.Parse(
            updatedFiber.LogicalOperationKey ?? instance.BeginStepOperation(instruction.Path).Value);
        updatedFiber = updatedFiber with { LogicalOperationKey = operationId.Value };
        var stepExecution = StepContextContracts.CreateExecution(
            instance.InstanceId,
            operationId,
            attempt);
        var forEachItem = ResolveForEachItemContext(state, fiber);
        var stepStartedAt = timeProvider.GetUtcNow();
        instance.StartStep(instruction.Path, stepStartedAt, instruction.Policy.Timeout);
        using var stuckTimer = options.StuckStepThreshold is { } threshold
            ? timeProvider.CreateTimer(
                _ =>
                {
                    if (!instance.Lifetime.TryEnterCallback(out var ownership)) return;
                    using (ownership) instance.MarkStuckStep(instruction.Path, timeProvider.GetUtcNow());
                },
                null,
                threshold,
                Timeout.InfiniteTimeSpan)
            : null;
        using var observation = OrcaCoreEphemeralDiagnostics.StartStep(
            instance.DefinitionId, instruction.Path, stepExecution);
        instance.SupervisedStep = observation;
        try
        {
            if (fiber.OwningScopeId is null)
            {
                var attemptState = plan.DetachedAttemptState
                    ? (TState)(CoreWorkflowValueCodec.Detach(instance.State, typeof(TState))
                        ?? throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                            "Root state deserialized to null before step execution."))
                    : instance.State;
                var stepContext = StepContextContracts.Create(
                    attemptState,
                    stepExecution,
                    resumedEvent,
                    timeProvider,
                    forEachItem);
                var physicalAttempt = instance.Lifetime.RunAsync(EphemeralWorkKind.PhysicalAttempt,
                    () => timeoutCancellation.RunAsync(() => ObserveAsync(() =>
                    {
                        if (ResolveStep(instruction) is not IStep<TState> rootStep)
                            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                                $"Compiled root step '{instruction.Path}' does not implement IStep<{typeof(TState).Name}>.");
                        return InvokeBusinessStepAsync(
                            () => rootStep.ExecuteAsync(stepContext, executionToken).AsTask(),
                            executionToken, instruction.Policy.Retry is not null || instance.Lifetime.IsAccepted);
                    })));
                if (!await AcceptResultAsync(physicalAttempt).ConfigureAwait(false))
                {
                    _ = instance.Lifetime.RunAsync(EphemeralWorkKind.CapacityRelease,
                        () => ownedGovernanceLease.RetainUntil(physicalAttempt));
                    if (instance.Lifetime.IsTerminal) return new StepTransition(state, InstanceTerminated: true);
                    result = TimeoutResult();
                }
                else
                {
                    result = await physicalAttempt.ConfigureAwait(false);
                    if (result is StepResult.Failed returned) originalStepFailure = returned.Error;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result is not StepResult.Failed && plan.DetachedAttemptState)
                    {
                        var committedState = (TState)(CoreWorkflowValueCodec.Detach(stepContext.State, typeof(TState))
                            ?? throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                                "Root state deserialized to null after step execution."));
                        instance.ReplaceState(committedState);
                    }
                    else if (result is not StepResult.Failed &&
                             !ReferenceEquals(stepContext.State, instance.State))
                    {
                        instance.ReplaceState(stepContext.State);
                    }
                }
            }
            else
            {
                var branch = ResolveBranch(plan, state, fiber);
                var localPayload = new StructuredSerializedValue(
                    branch.Input.BranchStateType,
                    branch.Input.BranchStateSchemaIdentity,
                    updatedFiber.LocalStatePayload ??
                        throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException("Branch state payload is missing."));
                var localState = codec.Deserialize(localPayload) ??
                    throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException("Branch state deserialized to null.");
                var physicalAttempt = instance.Lifetime.RunAsync(EphemeralWorkKind.PhysicalAttempt,
                    () => timeoutCancellation.RunAsync(() => ObserveAsync(() => StructuredInvocationCache.ExecuteStepAsync(
                    branch.Input.BranchStateType,
                    ResolveStep(instruction),
                    localState,
                    stepExecution,
                    resumedEvent,
                    timeProvider,
                    forEachItem,
                    resourceLease: null,
                    cancellationToken: executionToken, wrapExceptions: false,
                    stepFailure: static error => new BusinessStepException(error)).AsTask())));
                if (!await AcceptResultAsync(physicalAttempt).ConfigureAwait(false))
                {
                    _ = instance.Lifetime.RunAsync(EphemeralWorkKind.CapacityRelease,
                        () => ownedGovernanceLease.RetainUntil(physicalAttempt));
                    if (instance.Lifetime.IsTerminal) return new StepTransition(state, InstanceTerminated: true);
                    result = TimeoutResult();
                }
                else
                {
                    var invocation = await physicalAttempt.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    result = invocation.Result;
                    if (result is StepResult.Failed returned) originalStepFailure = returned.Error;
                    if (result is not StepResult.Failed || !plan.DetachedAttemptState)
                    {
                        updatedFiber = updatedFiber with
                        {
                            LocalStatePayload = codec.Serialize(
                                invocation.State,
                                branch.Input.BranchStateType,
                                branch.Input.BranchStateSchemaIdentity).Payload
                        };
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            instance.CompleteStep(instruction.Path, timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (
            Volatile.Read(ref timedOut) == 1 &&
            !cancellationToken.IsCancellationRequested)
        {
            instance.CompleteStep(instruction.Path, timeProvider.GetUtcNow());
            result = TimeoutResult();
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested &&
            error.CancellationToken == executionToken)
        {
            // Normalize cancellation propagated through a step-timeout child source
            // to the admitted execution token. Unrelated original errors retain
            // their identity even if Stopping happens concurrently.
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            instance.CompleteStep(instruction.Path, timeProvider.GetUtcNow());
            var failure = exception;
            if (exception is BusinessStepException business)
                originalStepFailure = business.InnerException;
            result = new StepResult.Failed(
                failure as OrcaCoreException ?? new WorkflowLifecycleException(failure.Message, failure));
        }
        finally { instance.SupervisedStep = null; }

        StepResult TimeoutResult() => workflowDeadline is { } end && end == expires
            ? new StepResult.Failed(global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.WorkflowDeadline(end))
            : TimedOutStepResult(operationId, attempt, instruction);

        if (workflowDeadline is { } end && timeProvider.GetUtcNow() >= end)
        {
            observation.Complete(global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.WorkflowDeadline(end));
            instance.Timeout(end, timeProvider.GetUtcNow());
            return new StepTransition(state, InstanceTerminated: true);
        }

        var stepError = (result as StepResult.Failed)?.Error;
        var retry = stepError is not null && attempt < maxAttempts && IsRetryEligible(stepError);
        observation.Complete(stepError, retry);
        if (retry)
        {
            return BlockForRetry(
                state,
                updatedFiber,
                instruction,
                instance,
                attempt,
                instruction.Policy.Retry?.Backoff ?? TimeSpan.Zero);
        }

        updatedFiber = updatedFiber with
        {
            RetryAttempt = 0,
            RetryNotBefore = null,
            LogicalOperationKey = null
        };

        var fibersWithState = new Dictionary<FiberId, FiberRecord>(state.Fibers)
        {
            [fiber.Id] = updatedFiber
        };
        state = state with { Fibers = fibersWithState };
        switch (result)
        {
            case StepResult.Completed:
            {
                var advanced = Advance(plan, state, updatedFiber, instruction);
                return new StepTransition(
                    advanced with
                    {
                        Scheduler = FiberScheduler.CompleteTurn(
                            advanced.Scheduler,
                            fiber.Id,
                            requeueSelected: true)
                    },
                    InstanceTerminated: false);
            }
            case StepResult.Failed failed:
            {
                var failure = FailureProvenance.Create(
                    plan,
                    state,
                    fiber,
                    instruction,
                    failed.Error.Code,
                    string.IsNullOrWhiteSpace(failed.Error.Message)
                        ? "The step failed without an exception message." : failed.Error.Message,
                    exceptionType: originalStepFailure is null ? null : originalStepFailure.GetType().FullName ?? originalStepFailure.GetType().Name);
                if (originalStepFailure is not null) instance.RememberOriginal(failure, originalStepFailure);
                if (fiber.OwningScopeId is { } scopeId)
                {
                    var scope = state.Scopes[scopeId];
                    var scopePlan = plan.GetScope(scope.ScopePlanId);
                    if (scope.Kind == CompiledScopeKind.ForEach)
                    {
                        var transition = ScopeReducer.RecordForEachTerminal(
                            state,
                            scopePlan,
                            scopeId,
                            fiber.Id,
                            resultPayload: null,
                            failure,
                            options.MaxConcurrentExecutionPathsPerInstance);
                        state = transition.State;
                        CancelTerminalFiberWaits(state);
                        var updatedScope = state.Scopes[scopeId];
                        if (transition.ScopeBecameJoinable)
                        {
                            state = await MergeAndResumeAsync(plan, state, updatedScope, instance).ConfigureAwait(false);
                            return new StepTransition(state, InstanceTerminated: false);
                        }

                        if (updatedScope.Phase == ExecutionScopePhase.Running)
                        {
                            return new StepTransition(state, InstanceTerminated: false);
                        }
                    }
                    else
                    {
                        var transition = ScopeReducer.RecordChildTerminals(
                            state,
                            scopeId,
                            [ChildTerminalOutcome.Failed(fiber.Id, failure)]);
                        state = transition.State;
                        CancelTerminalFiberWaits(state);
                        if (transition.ScopeBecameJoinable)
                        {
                            state = await MergeAndResumeAsync(plan, state, state.Scopes[scopeId], instance).ConfigureAwait(false);
                            return new StepTransition(state, InstanceTerminated: false);
                        }

                        if (state.Scopes[scopeId].Phase == ExecutionScopePhase.Running)
                        {
                            return new StepTransition(state, InstanceTerminated: false);
                        }
                    }
                }
                else
                {
                    var failedFibers = new Dictionary<FiberId, FiberRecord>(state.Fibers)
                    {
                        [fiber.Id] = FiberReducer.Fail(updatedFiber, failure)
                    };
                    state = state with
                    {
                        Fibers = failedFibers,
                        Scheduler = FiberScheduler.RemoveRunnable(state.Scheduler, [fiber.Id])
                    };
                }

                if (fiber.OwningScopeId is { } failedScopeId)
                    FailScope(state, state.Scopes[failedScopeId], instance);
                else
                {
                    CancelAllStructuredWaits();
                    FailInstance(instance, failure, instruction.Path);
                }
                return new StepTransition(state, InstanceTerminated: true);
            }
            default:
            {
                if (StepResultWaitAccessor.TryGetWait(result, out var eventContract, out var correlationId))
                {
                    activeExecution = await RegisterFiberWaitAsync(
                        plan,
                        state,
                        updatedFiber,
                        instruction,
                        instance,
                        eventContract,
                        correlationId,
                        cancellationToken).ConfigureAwait(false);
                    return new StepTransition(
                        activeExecution,
                        LifecycleMachine.TerminalStatuses.Contains(instance.Status));
                }

                var exception = new NotSupportedException(
                    $"Step result '{result.GetType().Name}' is durable-only and is not supported " +
                    "by the structured ephemeral adapter.");
                CancelAllStructuredWaits();
                instance.Fail(new WorkflowErrorDetails(
                    exception.GetType().Name,
                    exception.Message,
                    instruction.Path,
                    timeProvider.GetUtcNow()));
                _ = instance.ToSnapshot();
                throw exception;
            }
        }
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

    private static StepResult TimedOutStepResult(
        StepOperationId operationId,
        int attempt,
        CompiledInstruction instruction)
    {
        var timeout = instruction.Policy.Timeout ??
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Compiled timed step '{instruction.Path}' has no timeout.");
        return new StepResult.Failed(
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.StepTimeout(
                operationId,
                attempt,
                timeout));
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

    private object ResolveStep(CompiledInstruction instruction)
    {
        if (instruction.StepType is { } stepType)
        {
            if (serviceProvider is null)
            {
                throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                    $"Named step '{stepType.FullName}' requires a host service provider.");
            }

            return serviceProvider.GetService(stepType) ?? throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Named step '{stepType.FullName}' is not registered in the host service provider.");
        }

        var factory = instruction.Operation ?? throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
            $"Compiled step '{instruction.Path}' has no executable binding.");
        return StructuredInvocationCache.Invoke(factory) ?? throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
            $"Compiled step factory '{instruction.Path}' returned null.");
    }

    private static BranchId? BranchIdForFiber(
        CompiledWorkflowPlan plan,
        StructuredExecutionState state,
        FiberRecord fiber)
    {
        if (fiber.OwningScopeId is null)
        {
            return null;
        }

        var branch = ResolveBranch(plan, state, fiber);
        return new BranchId(branch.Ordinal, branch.BranchId);
    }

    private async Task ResumeFiberAsync(
        FiberId fiberId,
        RuntimeWaitRecord wait,
        EventEnvelope envelope,
        CancellationToken cancellationToken)
    {
        var execution = activeExecution ??
            throw new InvalidOperationException("The structured execution state is not initialized.");
        cancellationToken.ThrowIfCancellationRequested();
        var instance = activeInstance!;
        if (!execution.Fibers.TryGetValue(fiberId, out var blocked) ||
            blocked.Phase != FiberPhase.Blocked || !waitsByFiber.TryGetValue(fiberId, out var owned) ||
            !ReferenceEquals(owned, wait))
        {
            throw new InvalidOperationException("A matched wait must own a blocked fiber.");
        }

        var fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
        {
            [fiberId] = FiberReducer.Resume(blocked)
        };
        waitsByFiber.Remove(fiberId);
        // A signal can observe a typed publication, never its bytes or concrete reader.
        resumedEvents[fiberId] = wait.EventContract.BoundPayloadType is null
            ? new EventEnvelope(envelope.EventId, wait.EventContract, envelope.CorrelationId,
                envelope.OccurredAt, ReadOnlyMemory<byte>.Empty, envelope.CausationEventId)
            : envelope;
        activeExecution = execution with
        {
            Fibers = fibers,
            Scheduler = FiberScheduler.EnqueueResumed(execution.Scheduler, [fiberId])
        };
        using var executionToken = instance.CreateLinkedExecutionToken(
            instance.Lifetime.IsAccepted ? CancellationToken.None : cancellationToken);
        try
        {
            try { instance.CommitWaitEvent(wait, envelope); }
            finally { if (wait.EventCommitted) irreversibleProgress++; }
            // The interpreter is already on the stack for a buffered match. Let that
            // loop take the next turn, even with a full queue of consecutive waits.
            if (wait.MatchingDuringRegistration) return;
            await RunUntilBoundaryAsync(executionToken.Token).ConfigureAwait(false);
            if (instance.Status is WorkflowInstanceStatus.Terminated or WorkflowInstanceStatus.Cancelled)
                throw new OperationCanceledException(instance.Lifetime.TerminalCancellation);
        }
        catch (Exception error) when (instance.Lifetime.IsAccepted &&
            !executionToken.IsCancellationRequested && !instance.Lifetime.IsTerminal &&
            !(error is OperationCanceledException cancelled &&
              instance.Lifetime.IsStoppingCancellation(cancelled, executionToken.Token)))
        {
            var current = activeExecution!;
            var failedFiber = current.Fibers[FiberScheduler.SelectNext(current.Scheduler) ?? fiberId];
            FailExecutionBoundary(current, failedFiber, activePlan!.GetInstruction(failedFiber.InstructionId),
                instance, error);
        }
    }

    private async Task ResumeTimerFiberAsync(FiberId fiberId, CancellationToken cancellationToken)
    {
        var execution = activeExecution ??
            throw new InvalidOperationException("The structured execution state is not initialized.");
        if (!timersByFiber.Remove(fiberId, out var timer))
        {
            return;
        }

        if (!execution.Fibers.TryGetValue(fiberId, out var blocked) ||
            blocked.Phase != FiberPhase.Blocked ||
            blocked.Blocked?.Reason != FiberBlockedReason.Timer)
        {
            timersByFiber[fiberId] = timer;
            return;
        }

        var priorWaits = new Dictionary<FiberId, RuntimeWaitRecord>(waitsByFiber);
        var priorTimers = new Dictionary<FiberId, RuntimeTimerRecord>(timersByFiber);
        var progressBefore = irreversibleProgress;
        activeExecution = execution with
        {
            Fibers = new Dictionary<FiberId, FiberRecord>(execution.Fibers)
            {
                [fiberId] = FiberReducer.Resume(blocked)
            },
            Scheduler = FiberScheduler.EnqueueResumed(execution.Scheduler, [fiberId])
        };
        try
        {
            await RunUntilBoundaryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (activeInstance!.Lifetime.IsAccepted &&
            irreversibleProgress != progressBefore && !cancellationToken.IsCancellationRequested &&
            !activeInstance.Lifetime.IsTerminal &&
            !(error is OperationCanceledException cancelled &&
              activeInstance.Lifetime.IsStoppingCancellation(cancelled, cancellationToken)))
        {
            timer.MarkProgressCommitted();
            var current = activeExecution!;
            var currentFiber = current.Fibers[FiberScheduler.SelectNext(current.Scheduler) ?? current.RootFiberId];
            FailExecutionBoundary(current, currentFiber, activePlan!.GetInstruction(currentFiber.InstructionId),
                activeInstance, error);
        }
        catch
        {
            if (irreversibleProgress != progressBefore)
            {
                timer.MarkProgressCommitted();
                throw;
            }
            // Graph rewind cannot leave a registration owned by the discarded
            // graph. Retain unrelated records by exact identity, not key text.
            foreach (var owned in waitsByFiber.ToArray())
            {
                if (priorWaits.TryGetValue(owned.Key, out var prior) && ReferenceEquals(owned.Value, prior)) continue;
                activeInstance!.CancelWait(owned.Value);
                waitsByFiber.Remove(owned.Key);
            }
            foreach (var owned in timersByFiber.ToArray())
            {
                if (priorTimers.TryGetValue(owned.Key, out var prior) && ReferenceEquals(owned.Value, prior)) continue;
                activeInstance!.CancelTimer(owned.Value);
                timersByFiber.Remove(owned.Key);
            }
            activeExecution = execution;
            timersByFiber[fiberId] = timer;
            throw;
        }
    }

    private void CancelTerminalFiberWaits(StructuredExecutionState state)
    {
        RetireResourceWaits(state);
        var instance = activeInstance ??
            throw new InvalidOperationException("The structured execution instance is not initialized.");
        foreach (var owned in waitsByFiber
                     .Where(pair => state.Fibers[pair.Key].Phase != FiberPhase.Blocked)
                     .ToArray())
        {
            instance.CancelWait(owned.Value);
            waitsByFiber.Remove(owned.Key);
            resumedEvents.Remove(owned.Key);
        }

        foreach (var owned in timersByFiber
                     .Where(pair => state.Fibers[pair.Key].Phase != FiberPhase.Blocked)
                     .ToArray())
        {
            instance.CancelTimer(owned.Value);
            timersByFiber.Remove(owned.Key);
        }
    }

    private void CancelAllStructuredWaits()
    {
        RetireResourceWaits(null);
        var instance = activeInstance ??
            throw new InvalidOperationException("The structured execution instance is not initialized.");
        foreach (var wait in waitsByFiber.Values)
        {
            instance.CancelWait(wait);
        }

        waitsByFiber.Clear();
        foreach (var timer in timersByFiber.Values)
        {
            instance.CancelTimer(timer);
        }

        timersByFiber.Clear();
        resumedEvents.Clear();
    }

    private void FailScope(
        StructuredExecutionState state,
        ExecutionScopeRecord scope,
        WorkflowInstance<TState> instance)
    {
        var failures = scope.ForEach is { } forEach
            ? forEach.Outcomes.Values
                .Where(outcome => outcome.Failure is not null)
                .OrderBy(outcome => outcome.Index)
                .Select(outcome => outcome.Failure!)
                .ToArray()
            : scope.ChildFiberIds
                .Select(childId => state.Fibers[childId].Failure)
                .Where(candidate => candidate is not null)
                .Select(candidate => candidate!)
                .ToArray();
        var provenance = FailureProvenance.ForScope(FailurePlan, state, scope);
        var failure = ScopeReducer.AggregateFailures(
            failures,
            provenance.Location,
            provenance.Occurrence);
        CancelAllStructuredWaits();
        FailInstance(instance, failure, scope.ScopePlanId.Value);
    }

    private static CompiledBranchPlan ResolveBranch(
        CompiledWorkflowPlan plan,
        StructuredExecutionState state,
        FiberRecord fiber)
    {
        var scopeId = fiber.OwningScopeId ??
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException("Branch instruction has no owning scope.");
        var scope = state.Scopes[scopeId];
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

    private StructuredExecutionState StartScope(
        CompiledWorkflowPlan plan,
        StructuredExecutionState state,
        FiberRecord parent,
        CompiledInstruction instruction,
        TState rootState)
    {
        var scopePlan = plan.GetScope(new ScopePlanId($"scope:{instruction.Path}"));
        var parentState = ResolveFiberState(plan, state, parent, rootState);
        if (scopePlan.Kind == CompiledScopeKind.ForEach)
        {
            return ScopeReducer.StartForEachScope(
                state,
                parent.Id,
                scopePlan,
                MaterializeForEachDescriptors(scopePlan, parentState),
                options.MaxConcurrentExecutionPathsPerInstance).State;
        }

        var materializedInputs = scopePlan.Branches
            .OrderBy(branch => branch.Ordinal)
            .Select(branch => BranchInputMaterializer.Materialize(branch.Input, parentState))
            .ToArray();
        var started = ScopeReducer.StartScope(
            state,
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

    private object ResolveFiberState(
        CompiledWorkflowPlan plan,
        StructuredExecutionState state,
        FiberRecord fiber,
        TState rootState)
    {
        if (fiber.OwningScopeId is null)
        {
            return rootState ??
                throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException("Structured root state is null.");
        }

        var branch = ResolveBranch(plan, state, fiber);
        return codec.Deserialize(new StructuredSerializedValue(
            branch.Input.BranchStateType,
            branch.Input.BranchStateSchemaIdentity,
            fiber.LocalStatePayload ??
                throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException("Branch state payload is missing."))) ??
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException("Branch state deserialized to null.");
    }

    private CorrelationId ResolveWaitCorrelation(
        CompiledWorkflowPlan plan,
        StructuredExecutionState state,
        FiberRecord fiber,
        TState rootState,
        CompiledInstruction instruction)
    {
        try
        {
            return StructuredInvocationCache.Invoke(
                    instruction.Operation ??
                        throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                            $"Compiled wait '{instruction.Path}' has no selector."),
                    ResolveFiberState(plan, state, fiber, rootState)) as CorrelationId ??
                throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                    $"Compiled wait '{instruction.Path}' did not return a CorrelationId.");
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Compiled wait selector '{instruction.Path}' failed.",
                exception.InnerException);
        }
    }

    private sealed record StepTransition(
        StructuredExecutionState State,
        bool InstanceTerminated);

    private sealed record BranchTerminalTransition(
        StructuredExecutionState State,
        ScopeId ScopeId,
        bool ScopeBecameJoinable);
}
