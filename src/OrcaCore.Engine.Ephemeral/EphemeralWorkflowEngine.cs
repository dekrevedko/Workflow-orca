using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Concurrency;
using OrcaCore.Core.Definitions;
using OrcaCore.Core.Execution;
using OrcaCore.Core.Internal;
using OrcaCore.Core.Lifecycle;
using OrcaCore.Engine.Ephemeral.Diagnostics;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Engine.Ephemeral.Governance;
using OrcaCore.Engine.Ephemeral.Timers;
using OrcaCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace OrcaCore.Engine.Ephemeral;

/// <summary>
/// Executes registered workflow definitions in the current process without durable recovery.
/// </summary>
internal sealed class EphemeralWorkflowEngine : IDisposable
{
    private readonly ConcurrentDictionary<DefinitionKey, RegisteredDefinition> definitions = [];
    internal OrcaCore.Core.Compilation.WorkflowContractSet Contracts { get; } = new();
    private readonly InstanceExecutionLane executionLane;
    private readonly ResourceGovernanceCoordinator governance;
    private readonly EphemeralRetentionCoordinator retention;
    internal object VisibilityGate => retention.Gate;
    internal EphemeralSubscriptionRouting Subscriptions { get; }

    internal InstanceId? FindCorrelationTarget(
        DefinitionId definitionId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId) => routingIndex.FindUniqueOwner(definitionId, eventContract, correlationId);
    internal EphemeralRetentionCoordinator Retention => retention;
    internal EphemeralHostLifetime HostLifetime { get; }

    internal IReadOnlyList<GovernanceDebugSnapshot> GovernanceSnapshot() => governance.Snapshot();
    internal Func<InstanceId, ValueTask>? OperationPinAcquired => options.OperationPinAcquired;
    internal event Action? GovernanceWaitStarting
    {
        add => governance.WaitStarting += value;
        remove => governance.WaitStarting -= value;
    }
    private readonly IInstanceRegistry instanceRegistry;
    private readonly EphemeralWorkflowEngineOptions options;
    private readonly EphemeralRoutingIndex routingIndex = new();
    private readonly EphemeralTimerService timerService;
    private readonly TimeProvider timeProvider;
    private readonly YieldContinuationScheduler yieldContinuationScheduler;
    private readonly IServiceProvider? serviceProvider;

    internal event Action<InstanceId>? InstanceCommitted;

    /// <summary>
    /// Initializes an engine using system time and an in-memory instance registry.
    /// </summary>
    public EphemeralWorkflowEngine()
        : this(TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes an engine using the supplied time provider and an in-memory instance registry.
    /// </summary>
    public EphemeralWorkflowEngine(TimeProvider timeProvider)
        : this(timeProvider, new EphemeralWorkflowEngineOptions())
    {
    }

    /// <summary>
    /// Initializes an engine using the supplied time provider, options, and an in-memory instance registry.
    /// </summary>
    public EphemeralWorkflowEngine(
        TimeProvider timeProvider,
        EphemeralWorkflowEngineOptions options,
        IServiceProvider? serviceProvider = null)
        : this(timeProvider, options, new InMemoryInstanceRegistry(), CreateExecutionLane(options), serviceProvider)
    {
    }

    /// <summary>
    /// Initializes an engine from the validated public host-governance contract.
    /// </summary>
    public EphemeralWorkflowEngine(
        TimeProvider timeProvider,
        global::OrcaCore.Hosting.EphemeralEngineHostOptions options,
        IServiceProvider? serviceProvider = null)
        : this(
            timeProvider,
            EphemeralWorkflowEngineOptions.FromHostOptions(options),
            serviceProvider)
    {
    }

    internal EphemeralWorkflowEngine(
        TimeProvider timeProvider,
        IInstanceRegistry instanceRegistry,
        InstanceExecutionLane executionLane)
        : this(timeProvider, new EphemeralWorkflowEngineOptions(), instanceRegistry, executionLane, null)
    {
    }

    internal EphemeralWorkflowEngine(
        TimeProvider timeProvider,
        EphemeralWorkflowEngineOptions options,
        IInstanceRegistry instanceRegistry,
        InstanceExecutionLane executionLane,
        IServiceProvider? serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(instanceRegistry);
        ArgumentNullException.ThrowIfNull(executionLane);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxPendingEventsPerInstance);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxConsumedEventIdsPerInstance);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxLifecycleEventsPerInstance);

        var applicationStopping = serviceProvider?.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        this.timeProvider = timeProvider;
        this.options = options;
        this.instanceRegistry = instanceRegistry;
        this.executionLane = executionLane;
        this.serviceProvider = serviceProvider;
        HostLifetime = new EphemeralHostLifetime(timeProvider, new object(), StopOwnedWorkAsync);
        retention = new EphemeralRetentionCoordinator(timeProvider, options.TerminalRetention, HostLifetime);
        Subscriptions = new(this, timeProvider);
        executionLane.HostLifetime = HostLifetime;
        governance = new ResourceGovernanceCoordinator(options);
        timerService = new EphemeralTimerService(timeProvider);
        timerService.HostLifetime = HostLifetime;
        yieldContinuationScheduler = new YieldContinuationScheduler(executionLane);
        timerService.SetDueDispatcher((owner, token) => FireDueTimersCoreAsync(token, owner));
        HostLifetime.Attach(applicationStopping);
    }

    private static InstanceExecutionLane CreateExecutionLane(EphemeralWorkflowEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return new InstanceExecutionLane(options.LaneWorkItemEnqueued);
    }

    public void Dispose() { HostLifetime.Dispose(); retention.Dispose(); timerService.Dispose(); Subscriptions.Dispose(); }

    private async Task StopOwnedWorkAsync()
    {
        // A failed producer cleanup loses the proof, but must not prevent the
        // remaining producers from sealing or other instances from cancelling.
        try { retention.Dispose(); }
        catch (Exception) { HostLifetime.Fault(); }
        // Capture per-instance ownership and its absolute workflow deadline before
        // disposing ordinary wakes. Shutdown can then finish the election independently.
        var sealedTimers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = instanceRegistry.List().OfType<IWorkflowInstance>()
            .Select(instance => StopInstanceAsync(instance, sealedTimers.Task)).ToArray();
        try { timerService.Dispose(); }
        catch (Exception) { HostLifetime.Fault(); }
        finally { sealedTimers.TrySetResult(); }
        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    private async Task StopInstanceAsync(IWorkflowInstance instance, Task sealedTimers)
    {
        if (!instance.Lifetime.TryOwn(out var ownership)) return;
        using var stopOwnership = ownership;
        var deadlineOwner = instance.Lifetime.IsAccepted && instance.Lifetime.WorkflowDeadline is { } deadline
            ? WatchShutdownDeadlineAsync(instance, deadline)
            : Task.CompletedTask;
        await sealedTimers.ConfigureAwait(false);
        if (!instance.Lifetime.IsAccepted)
        {
            instance.SignalCancellation();
            instance.Lifetime.TryBeginAbort();
            await executionLane.RunControlAsync(instance.InstanceId, _ =>
            {
                if (!instance.Lifetime.IsTerminal)
                    CommitSnapshot(instance.Terminate(timeProvider.GetUtcNow()));
                return true;
            }).ConfigureAwait(false);
            // The start owns publication until its own error/acceptance decision.
            // Fencing cannot retire it while its return path still uses the unit.
        }
        else
        {
            instance.TryRequestCancellation(timeProvider.GetUtcNow());
            await executionLane.RunControlAsync(instance.InstanceId,
                active => ApplyStop(instance, active, terminate: false)).ConfigureAwait(false);

            await deadlineOwner.ConfigureAwait(false);
        }
    }

    private async Task WatchShutdownDeadlineAsync(IWorkflowInstance instance, DateTimeOffset deadline)
    {
        // Arm before the ordinary producers are sealed. A blocked Dispose must
        // not hide expiry from a reader supervising a still-running invocation.
        var terminal = instance.Lifetime.TerminalCancellation;
        while (!instance.Lifetime.IsTerminal)
        {
            var remaining = deadline - timeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                await executionLane.RunControlAsync(instance.InstanceId,
                    active => ApplyStop(instance, active, terminate: false)).ConfigureAwait(false);
                continue;
            }
            using var cancelWake = CancellationTokenSource.CreateLinkedTokenSource(terminal);
            var due = TimeSpan.FromMilliseconds(Math.Ceiling(ExecutionDeadline.NextWake(remaining).TotalMilliseconds));
            var wake = Task.Delay(due, timeProvider, cancelWake.Token);
            if (timeProvider.GetUtcNow() >= deadline)
            {
                await cancelWake.CancelAsync().ConfigureAwait(false);
                continue;
            }
            try { await wake.ConfigureAwait(false); }
            catch (OperationCanceledException) when (terminal.IsCancellationRequested) { return; }
        }
    }

    private (InstanceDecision Decision, EphemeralWorkflowInstanceSnapshot Snapshot) ApplyStop(
        IWorkflowInstance instance, bool active, bool terminate)
    {
        var now = timeProvider.GetUtcNow();
        var deadline = instance.Lifetime.WorkflowDeadline;
        var decision = InstanceDecisionOrder.Elect(instance.Lifetime.IsTerminal,
            now >= deadline, terminate, cancel: true, stepExpired: false);
        switch (decision)
        {
            case InstanceDecision.Final:
                return (decision, instance.GetPublishedSnapshot());
            case InstanceDecision.WorkflowTimeout:
                return (decision, CommitSnapshot(instance.Timeout(deadline!.Value, now)));
            case InstanceDecision.Terminate:
                instance.SignalCancellation();
                return (decision, CommitSnapshot(instance.Terminate(now)));
            default:
                if (!active) return (decision, CommitSnapshot(instance.Cancel(now)));
                return (decision, instance.ToSnapshot());
        }
    }

    internal bool IsTimerDispatching => timerService.IsDispatching;

    /// <summary>
    /// Registers a workflow definition version for later starts.
    /// </summary>
    public void RegisterDefinition<TState>(WorkflowDefinition<TState> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ValidateDefinition(definition);

        var plan = (global::OrcaCore.Core.Compilation.CompiledWorkflowPlan)
            WorkflowDefinitionRuntime.GetPlan(definition);
        if (Contracts.Bind([new global::OrcaCore.Core.Compilation.WorkflowContractCandidate(
            definition.DefinitionId.Value, definition.DefinitionVersion.Value, plan.Fingerprint, plan.Contracts)])
            is { } mismatch)
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                mismatch.Diagnostic);
        var registered = new RegisteredDefinition(
            definition,
            definition.DefinitionVersion,
            typeof(TState),
            plan.Fingerprint);
        definitions.AddOrUpdate(
            new DefinitionKey(definition.DefinitionId, definition.DefinitionVersion),
            registered,
            (_, existing) => SameRegistration(existing, registered)
                ? existing
                : throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                    $"Workflow definition '{definition.DefinitionId}' is already registered with " +
                    $"version '{existing.DefinitionVersion}', state type '{existing.StateType.FullName}', " +
                    $"and fingerprint '{existing.Fingerprint}'. Candidate version: " +
                    $"'{registered.DefinitionVersion}', candidate fingerprint: '{registered.Fingerprint}'."));
    }

    internal void ValidateDefinition<TState>(WorkflowDefinition<TState> definition)
    {
        var missingTransientPools = PreflightDefinition(definition);
        if (missingTransientPools.Count > 0)
        {
            OrcaCoreEphemeralDiagnostics.RecordHostCompatibilityFailure(
                OrcaCoreDiagnostics.MissingTransientPoolsError);
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                "HostIncompatible.MissingTransientPools: " +
                string.Join(", ", missingTransientPools.Select(pool => pool.Value)));
        }
    }

    internal IReadOnlyList<TransientPoolName> PreflightDefinition<TState>(
        WorkflowDefinition<TState> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var plan = (global::OrcaCore.Core.Compilation.CompiledWorkflowPlan)
            WorkflowDefinitionRuntime.GetPlan(definition);
        if (plan.Mode == global::OrcaCore.Core.Compilation.WorkflowExecutionMode.Durable)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Workflow definition '{definition.DefinitionId}' contains durable-only nodes " +
                "(RunChild/RunChildren) and cannot be registered on the ephemeral engine.");
        }

        if (plan.Instructions.Count == 0 ||
            plan.Instructions[0] is not
            {
                Kind: global::OrcaCore.Core.Compilation.CompiledInstructionKind.Init,
                InputType: not null,
                Operation: Func<object?, TState>
            })
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Workflow definition '{definition.DefinitionId}' requires a compiled Init instruction.");
        }

        if (definition.Policies.Retry is not null)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                "Definition-level retry is not supported by the ephemeral engine because replaying the whole " +
                "definition could duplicate completed side effects. Apply retry to individual steps instead.");
        }

        var missingTransientPools = plan.Instructions
            .Select(instruction => instruction.Policy.TransientPoolKey)
            .Where(pool => pool is not null && !options.TransientPools.ContainsKey(pool))
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .OrderBy(pool => pool, StringComparer.Ordinal)
            .Select(TransientPoolName.Create)
            .ToArray();
        return missingTransientPools;
    }

    /// <summary>
    /// Starts a registered workflow and runs it inline to suspension or terminal status.
    /// </summary>
    internal async Task<EphemeralWorkflowInstanceSnapshot> StartCoreAsync<TInput, TState>(
        DefinitionId definitionId,
        TInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definitionId);
        var matches = definitions
            .Where(pair => pair.Key.DefinitionId.Equals(definitionId))
            .Select(pair => pair.Key.DefinitionVersion)
            .ToArray();
        if (matches.Length == 0)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"No workflow definition is registered for definition id '{definitionId}'.");
        }

        if (matches.Length > 1)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Multiple workflow definition versions are registered for definition id '{definitionId}'. " +
                "Start through an exact definition handle.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var ownership = HostLifetime.AdmitStart();
        var detached = (TInput)CoreWorkflowValueCodec.Detach(input, typeof(TInput))!;
        var snapshot = await StartDetachedCoreAsync<TInput, TState>(
            definitionId,
            matches[0],
            detached,
            cancellationToken).ConfigureAwait(false);
        if (!TryAcceptStart(snapshot.InstanceId, cancellationToken))
        {
            await AbortProvisionalStartAsync(snapshot.InstanceId).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new WorkflowRoutingException("The provisional start is no longer available.");
        }
        return snapshot;
    }

    /// <summary>
    /// Starts an exact registered workflow version for a catalog-resolved definition handle.
    /// </summary>
    internal async Task<EphemeralWorkflowInstanceSnapshot> StartDetachedCoreAsync<TInput, TState>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        TInput input,
        CancellationToken cancellationToken,
        bool enforceUniqueWaits = false)
    {
        ArgumentNullException.ThrowIfNull(definitionId);
        var commandStopwatch = Stopwatch.StartNew();
        using var activity = OrcaCoreEphemeralDiagnostics.StartOperation(OrcaCoreDiagnostics.StartOperation);
        cancellationToken.ThrowIfCancellationRequested();

        if (!definitions.TryGetValue(
                new DefinitionKey(definitionId, definitionVersion),
                out var registeredDefinition))
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"No workflow definition is registered for definition id '{definitionId}' " +
                $"and version '{definitionVersion}'.");
        }

        if (registeredDefinition.Definition is not WorkflowDefinition<TState> definition)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Workflow definition '{definitionId}' was not registered for state type '{typeof(TState).Name}'.");
        }

        var instanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        using var startOwnership = HostLifetime.AdmitStart();
        WorkflowInstance<TState>? instance = null;
        try
        {
            var snapshot = await executionLane.RunAsync(
                instanceId,
                async laneCancellationToken =>
                {
                    HostLifetime.RequireOpen();
                    var adapter = new InMemoryExecutionStateAdapter<TState>(
                        timeProvider,
                        new SuspensionScheduler<TState>(timeProvider, timerService),
                        governance,
                        yieldContinuationScheduler,
                        committed => CommitSnapshot(committed),
                        options,
                        serviceProvider,
                        Contracts);
                    instance = await adapter.RunAsync(
                        definition,
                        input,
                        instanceId,
                        initializedInstance =>
                        {
                            instance = initializedInstance;
                            if (enforceUniqueWaits) initializedInstance.SetCorrelationIndex(routingIndex);
                            initializedInstance.Subscriptions = Subscriptions;
                            initializedInstance.Lifetime.Initialize(
                                () => RemoveReleasedInstance(initializedInstance), options.WorkCompletionPending, retention);
                            instanceRegistry.Save(initializedInstance);
                            if (HostLifetime.IsStopping) initializedInstance.SignalCancellation();
                        },
                        laneCancellationToken).ConfigureAwait(false);

                    return CommitSnapshot(instance.ToSnapshot());
                },
                cancellationToken).ConfigureAwait(false);

            if (HostLifetime.IsStopping)
            {
                if (instance is not null) await instance.Lifetime.ProvisionalReturn.ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                throw new EphemeralHostStoppingException();
            }
            snapshot = instance is null
                ? snapshot
                : await yieldContinuationScheduler
                    .ReadSnapshotOnLaneAsync(instance, instanceId, cancellationToken)
                    .ConfigureAwait(false);
            commandStopwatch.Stop();
            activity?.SetTag(OrcaCoreDiagnostics.InstanceIdKey, snapshot.InstanceId.ToString());
            activity?.SetTag(OrcaCoreDiagnostics.DefinitionIdKey, snapshot.DefinitionId.ToString());
            activity?.SetTag(OrcaCoreDiagnostics.StatusKey, snapshot.Status.ToString());
            OrcaCoreEphemeralDiagnostics.RecordCommand(
                snapshot.DefinitionId,
                OrcaCoreDiagnostics.StartOperation,
                snapshot.Status,
                commandStopwatch.Elapsed);
            OrcaCoreEphemeralDiagnostics.RecordWorkflowStarted(snapshot.DefinitionId);
            return snapshot;
        }
        catch (Exception original)
        {
            if (instance is not null)
            {
                try { await AbortProvisionalStartAsync(instance).ConfigureAwait(false); }
                catch (Exception cleanupError) { original.Data["OrcaCore.AbortCleanupError"] = cleanupError; }
            }
            throw;
        }
    }

    /// <summary>
    /// Starts a registered workflow and returns the approved detached application snapshot.
    /// </summary>
    public async Task<global::OrcaCore.WorkflowInstanceSnapshot> StartAsync<TInput, TState>(
        DefinitionId definitionId,
        TInput input,
        CancellationToken cancellationToken) =>
        ToApplicationSnapshot(await StartCoreAsync<TInput, TState>(
            definitionId,
            input,
            cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Starts a short-running workflow and returns its approved terminal application snapshot.
    /// </summary>
    public async Task<global::OrcaCore.WorkflowInstanceSnapshot> AwaitCompletionAsync<TInput, TState>(
        DefinitionId definitionId,
        TInput input,
        CancellationToken cancellationToken) =>
        ToApplicationSnapshot(await AwaitCompletionCoreAsync<TInput, TState>(
            definitionId,
            input,
            cancellationToken).ConfigureAwait(false));

    /// <summary>Fires due transient timers and returns approved application snapshots.</summary>
    public async Task<IReadOnlyList<global::OrcaCore.WorkflowInstanceSnapshot>> FireDueTimersAsync(
        CancellationToken cancellationToken) =>
        (await FireDueTimersCoreAsync(cancellationToken).ConfigureAwait(false))
            .Select(ToApplicationSnapshot)
            .ToArray();

    /// <summary>Delivers an event to one instance and returns its approved application snapshot.</summary>
    public async Task<global::OrcaCore.WorkflowInstanceSnapshot> RaiseEventAsync<TState>(
        InstanceId instanceId,
        EventEnvelope envelope,
        CancellationToken cancellationToken) =>
        ToApplicationSnapshot(await RaiseEventCoreAsync<TState>(
            instanceId,
            envelope,
            cancellationToken).ConfigureAwait(false));

    /// <summary>Delivers an event by unique correlation and returns its approved application snapshot.</summary>
    public async Task<global::OrcaCore.WorkflowInstanceSnapshot> RaiseEventByCorrelationAsync<TState>(
        EventEnvelope envelope,
        CancellationToken cancellationToken) =>
        ToApplicationSnapshot(await RaiseEventByCorrelationCoreAsync<TState>(
            envelope,
            cancellationToken).ConfigureAwait(false));

    private global::OrcaCore.WorkflowInstanceSnapshot ToApplicationSnapshot(
        EphemeralWorkflowInstanceSnapshot snapshot)
    {
        if (!definitions.TryGetValue(
                new DefinitionKey(snapshot.DefinitionId, snapshot.DefinitionVersion),
                out var registration))
        {
            throw new InvalidOperationException(
                $"Definition '{snapshot.DefinitionId}' is not registered for snapshot projection.");
        }

        var fingerprint = new global::OrcaCore.DefinitionFingerprint(registration.Fingerprint);
        var terminal = LifecycleMachine.TerminalStatuses.Contains(snapshot.Status);
        return new global::OrcaCore.WorkflowInstanceSnapshot(
            snapshot.InstanceId,
            global::OrcaCore.WorkflowMode.Ephemeral,
            snapshot.DefinitionId,
            snapshot.DefinitionVersion,
            fingerprint,
            snapshot.Status,
            snapshot.CreatedAt,
            terminal ? snapshot.UpdatedAt : null,
            string.IsNullOrWhiteSpace(snapshot.EndOutcomeName)
                ? null
                : global::OrcaCore.WorkflowOutcomeName.Create(snapshot.EndOutcomeName),
            snapshot.StructuredFailure ?? ToApplicationFailure(snapshot.ErrorSummary),
            snapshot.ActiveWaits.Select(wait => new global::OrcaCore.ActiveWaitSnapshot(
                wait.WaitId,
                FailureProvenance.LocationFromCompilerPath(wait.AuthoredPath),
                wait.SubscriptionName is null ? wait.EventContract : null,
                wait.CorrelationId,
                wait.RegisteredAt,
                wait.Deadline,
                wait.SubscriptionName,
                wait.SubscriptionContracts)).ToArray());
    }

    private static global::OrcaCore.WorkflowFailure? ToApplicationFailure(string? errorSummary)
    {
        if (string.IsNullOrWhiteSpace(errorSummary))
        {
            return null;
        }

        var separator = errorSummary.IndexOf(':', StringComparison.Ordinal);
        var code = separator > 0 ? errorSummary[..separator] : "WF-RUNTIME-FAILED";
        var message = separator > 0 ? errorSummary[(separator + 1)..].Trim() : errorSummary;
        return global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.WorkflowFailure(
            code,
            message,
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.AuthoredLocation("workflow:$"),
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RootFailureOccurrence(),
            []);
    }


    private static bool SameRegistration(
        RegisteredDefinition existing,
        RegisteredDefinition candidate)
    {
        return existing.DefinitionVersion == candidate.DefinitionVersion &&
            existing.StateType == candidate.StateType &&
            string.Equals(existing.Fingerprint, candidate.Fingerprint, StringComparison.Ordinal);
    }

    private sealed record RegisteredDefinition(
        object Definition,
        DefinitionVersion DefinitionVersion,
        Type StateType,
        string Fingerprint);

    private readonly record struct DefinitionKey(
        DefinitionId DefinitionId,
        DefinitionVersion DefinitionVersion);

    internal DateTimeOffset GetUtcNow()
    {
        return timeProvider.GetUtcNow();
    }

    /// <summary>
    /// Starts a short-running workflow and returns its terminal snapshot.
    /// </summary>
    internal async Task<EphemeralWorkflowInstanceSnapshot> AwaitCompletionCoreAsync<TInput, TState>(
        DefinitionId definitionId,
        TInput input,
        CancellationToken cancellationToken)
    {
        var snapshot = await StartCoreAsync<TInput, TState>(
            definitionId,
            input,
            cancellationToken).ConfigureAwait(false);

        if (!LifecycleMachine.TerminalStatuses.Contains(snapshot.Status))
        {
            throw new WorkflowLifecycleException(
                $"Workflow instance '{snapshot.InstanceId}' did not reach a terminal status synchronously.");
        }

        return snapshot;
    }

    /// <summary>
    /// Fires all transient timers whose due time has passed in this process.
    /// </summary>
    internal async Task<IReadOnlyList<EphemeralWorkflowInstanceSnapshot>> FireDueTimersCoreAsync(
        CancellationToken cancellationToken, InstanceId? owner = null)
    {
        using var activity = OrcaCoreEphemeralDiagnostics.StartOperation(OrcaCoreDiagnostics.FireDueTimersOperation);
        cancellationToken.ThrowIfCancellationRequested();

        var dueTimers = timerService.ClaimDueTimers(owner);
        if (dueTimers.Count == 0)
        {
            return [];
        }

        var snapshots = new List<EphemeralWorkflowInstanceSnapshot>(dueTimers.Count);
        for (var index = 0; index < dueTimers.Count; index++)
        {
            var timer = dueTimers[index];
            var commandStopwatch = Stopwatch.StartNew();
            if (!TryGetFacadeInstance(timer.InstanceId, out var timerInstance) ||
                !timerInstance!.Lifetime.TryOwn(out var timerOwnership))
            {
                timerService.Complete(timer);
                continue;
            }
            var timerCompleted = false;
            try
            {
                var snapshot = await executionLane.RunAsync<EphemeralWorkflowInstanceSnapshot?>(
                        timer.InstanceId,
                        async laneCancellationToken =>
                        {
                            var now = timeProvider.GetUtcNow();
                            if (!timerService.TryBeginFiring(timer, now)) return null;
                            if (timerInstance.Lifetime.WorkflowDeadline is { } deadline && now >= deadline)
                                return CommitSnapshot(timerInstance.Timeout(deadline, now));

                            using var linkedCancellation = timerInstance.CreateLinkedExecutionToken(
                                timerInstance.Lifetime.IsAccepted ? CancellationToken.None : laneCancellationToken);
                            return CommitSnapshot(await timer.FireAsync(now, linkedCancellation.Token).ConfigureAwait(false));
                        },
                        cancellationToken).ConfigureAwait(false);

                if (snapshot is null) continue;
                timerService.Complete(timer);
                timerCompleted = true;
                snapshot = await yieldContinuationScheduler
                    .ReadSnapshotOnLaneAsync(timerInstance, timer.InstanceId, cancellationToken)
                    .ConfigureAwait(false);

                snapshots.Add(snapshot);
                commandStopwatch.Stop();
                OrcaCoreEphemeralDiagnostics.RecordCommand(
                    snapshot.DefinitionId,
                    OrcaCoreDiagnostics.FireDueTimersOperation,
                    snapshot.Status,
                    commandStopwatch.Elapsed);
            }
            catch
            {
                for (var releaseIndex = timerCompleted ? index + 1 : index; releaseIndex < dueTimers.Count; releaseIndex++)
                {
                    timerService.Release(dueTimers[releaseIndex]);
                }

                throw;
            }
            finally
            {
                await timerInstance.Lifetime.FinishAsync(timerOwnership!, EphemeralWorkKind.TimerDispatch)
                    .ConfigureAwait(false);
            }
        }

        return snapshots;
    }

    /// <summary>
    /// Delivers an event directly to one known instance and resumes it when an active wait matches.
    /// </summary>
    internal async Task<EphemeralWorkflowInstanceSnapshot> RaiseEventCoreAsync<TState>(
        InstanceId instanceId,
        EventEnvelope envelope,
        CancellationToken cancellationToken) =>
        (await DeliverEventAsync<TState>(instanceId, envelope, cancellationToken).ConfigureAwait(false)).Snapshot;

    internal async Task WakeSubscriptionAsync(EphemeralSubscriptionRouting.Delivery delivery)
    {
        var instance = delivery.Target;
        if (!instance.Lifetime.TryOwn(out var ownership)) return;
        using (ownership)
        {
            try
            {
                await executionLane.RunAsync(instance.InstanceId, async _ =>
                {
                    if (instance.Lifetime.IsTerminal || instance.IsCancellationRequested) return;
                    var now = timeProvider.GetUtcNow();
                    if (instance.Lifetime.WorkflowDeadline is { } deadline && now >= deadline)
                    {
                        CommitSnapshot(instance.Timeout(deadline, now));
                        return;
                    }
                    using var execution = instance.CreateLinkedExecutionToken(CancellationToken.None);
                    if (await instance.MatchSubscriptionAsync(now, execution.Token).ConfigureAwait(false) is { } snapshot)
                        CommitSnapshot(snapshot);
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (instance.Lifetime.IsTerminal || instance.IsCancellationRequested || HostLifetime.IsStopping)
            {
                // The terminal election drains the target independently of the sender.
            }
            catch (Exception)
            {
                Subscriptions.Resolve(delivery, consumed: false);
            }
        }
    }

    internal async Task<(EphemeralWorkflowInstanceSnapshot Snapshot, EphemeralEventRouteStatus Status)> DeliverEventAsync<TState>(
        InstanceId instanceId,
        EventEnvelope envelope,
        CancellationToken cancellationToken,
        EphemeralDeliveryAdmission? admission = null)
    {
        var commandStopwatch = Stopwatch.StartNew();
        using var activity = OrcaCoreEphemeralDiagnostics.StartOperation(OrcaCoreDiagnostics.RaiseEventOperation);
        ArgumentNullException.ThrowIfNull(envelope);
        ValidateEventEnvelope(envelope);
        cancellationToken.ThrowIfCancellationRequested();

        if (!instanceRegistry.TryGet(instanceId, out var registeredInstance))
        {
            throw new WorkflowRoutingException(
                $"No workflow instance exists for instance id '{instanceId}'.");
        }

        if (registeredInstance is not WorkflowInstance<TState> instance)
        {
            throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionException(
                $"Workflow instance '{instanceId}' is not using state type '{typeof(TState).Name}'.");
        }

        if (AuthoredInvocation.Contains(instance.Lifetime))
            throw new WorkflowRoutingException("A workflow callback cannot route an event to its own active instance.");

        using var eventOwnership = instance.Lifetime.Own();

        var matchedWait = ((IWorkflowInstance)instance).GetPublishedSnapshot().ActiveWaits.FirstOrDefault(wait =>
            wait.SubscriptionName is null && wait.EventContract.Equals(envelope.EventContract) &&
            envelope.CorrelationId.Equals(wait.CorrelationId));

        var (snapshot, status) = await executionLane.RunAsync(
                instanceId,
                async laneCancellationToken =>
                {
                    // Deduplication, current-wait validation, match and successful admission
                    // are one owner turn. A queued duplicate cannot take a successor wait.
                    if (admission is not null)
                    {
                        var current = ((IWorkflowInstance)instance).GetPublishedSnapshot();
                        if (admission.Classify(current) is { } rejected)
                            return (current, rejected);
                    }
                    try
                    {
                        var now = timeProvider.GetUtcNow();
                        if (instance.Lifetime.WorkflowDeadline is { } deadline && now >= deadline)
                            return (CommitSnapshot(instance.Timeout(deadline, now)), EphemeralEventRouteStatus.InstanceTerminal);

                        using var linkedCancellation = instance.CreateLinkedExecutionToken(laneCancellationToken);
                        var committed = CommitSnapshot(await instance
                            .RaiseEventAsync(envelope, now, linkedCancellation.Token)
                            .ConfigureAwait(false));
                        return (committed, EphemeralEventRouteStatus.Accepted);
                    }
                    finally
                    {
                        // Finish before a queued successor can classify the same ID. A
                        // post-match cancellation cannot undo a committed consumption.
                        admission?.Complete(instance.HasConsumedEvent(envelope.EventId));
                    }
                },
                cancellationToken).ConfigureAwait(false);
        if (status != EphemeralEventRouteStatus.Accepted) return (snapshot, status);

        snapshot = await yieldContinuationScheduler
            .ReadSnapshotOnLaneAsync(instance, instanceId, CancellationToken.None)
            .ConfigureAwait(false);
        commandStopwatch.Stop();
        activity?.SetTag(OrcaCoreDiagnostics.InstanceIdKey, snapshot.InstanceId.ToString());
        activity?.SetTag(OrcaCoreDiagnostics.DefinitionIdKey, snapshot.DefinitionId.ToString());
        activity?.SetTag(OrcaCoreDiagnostics.StatusKey, snapshot.Status.ToString());
        activity?.SetTag(OrcaCoreDiagnostics.EventTypeKey, envelope.EventContract.EventName.Value);
        OrcaCoreEphemeralDiagnostics.RecordCommand(
            snapshot.DefinitionId,
            OrcaCoreDiagnostics.RaiseEventOperation,
            snapshot.Status,
            commandStopwatch.Elapsed);
        OrcaCoreEphemeralDiagnostics.RecordEventDelivered(
            snapshot.DefinitionId,
            envelope.EventContract.EventName,
            snapshot.Status);
        if (matchedWait is not null && snapshot.ActiveWaits.All(wait => !wait.WaitId.Equals(matchedWait.WaitId)))
        {
            OrcaCoreEphemeralDiagnostics.RecordWaitMatched(
                snapshot.DefinitionId,
                matchedWait.EventContract.EventName,
                timeProvider.GetUtcNow() - matchedWait.RegisteredAt);
        }

        return (snapshot, status);
    }

    internal async Task<global::OrcaCore.WorkflowCancellationRequestStatus> RequestCancellationAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        var commandStopwatch = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();

        if (!instanceRegistry.TryGet(instanceId, out var registeredInstance) ||
            registeredInstance is not IWorkflowInstance instance)
        {
            throw new WorkflowRoutingException(
                $"No workflow instance exists for instance id '{instanceId}'.");
        }

        if (!instance.Lifetime.TryOwn(out var commandLease))
            return global::OrcaCore.WorkflowCancellationRequestStatus.AlreadyTerminal;
        using var commandOwnership = commandLease;
        var requestedAt = timeProvider.GetUtcNow();
        if (requestedAt >= instance.Lifetime.WorkflowDeadline)
        {
            var expired = await executionLane.RunControlAsync(instanceId,
                active => ApplyStop(instance, active, terminate: false)).ConfigureAwait(false);
            if (expired.Decision is InstanceDecision.WorkflowTimeout or InstanceDecision.Final)
                return global::OrcaCore.WorkflowCancellationRequestStatus.AlreadyTerminal;
        }
        var disposition = instance.TryRequestCancellation(requestedAt);
        if (disposition != global::OrcaCore.WorkflowCancellationRequestStatus.Requested)
        {
            return disposition;
        }

        // Publish the accepted request even while the detached step is rolling back.
        var result = await executionLane.RunControlAsync(instanceId,
            active => ApplyStop(instance, active, terminate: false)).ConfigureAwait(false);
        commandStopwatch.Stop();
        OrcaCoreEphemeralDiagnostics.RecordCommand(
            result.Snapshot.DefinitionId,
            OrcaCoreDiagnostics.RequestCancellationOperation,
            result.Snapshot.Status,
            commandStopwatch.Elapsed);
        if (result.Decision != InstanceDecision.Final && LifecycleMachine.TerminalStatuses.Contains(result.Snapshot.Status))
            OrcaCoreEphemeralDiagnostics.RecordTerminalLifecycle(result.Snapshot.DefinitionId, result.Snapshot.Status);
        return disposition;
    }

    internal async Task<EphemeralWorkflowInstanceSnapshot> CancelInstanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        _ = await RequestCancellationAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return instanceRegistry.TryGet(instanceId, out var registeredInstance) &&
               registeredInstance is IWorkflowInstance instance
            ? instance.GetPublishedSnapshot()
            : throw new WorkflowRoutingException(
                $"No workflow instance exists for instance id '{instanceId}'.");
    }

    internal async Task<global::OrcaCore.WorkflowTerminationStatus> RequestTerminationAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        var commandStopwatch = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();

        if (!instanceRegistry.TryGet(instanceId, out var registeredInstance) ||
            registeredInstance is not IWorkflowInstance instance)
        {
            throw new WorkflowRoutingException(
                $"No workflow instance exists for instance id '{instanceId}'.");
        }

        if (!instance.Lifetime.TryOwn(out var commandLease))
            return global::OrcaCore.WorkflowTerminationStatus.AlreadyTerminal;
        using var commandOwnership = commandLease;
        var result = await executionLane.RunControlAsync(instanceId,
            active => ApplyStop(instance, active, terminate: true)).ConfigureAwait(false);
        commandStopwatch.Stop();
        OrcaCoreEphemeralDiagnostics.RecordCommand(
            result.Snapshot.DefinitionId,
            OrcaCoreDiagnostics.RequestTerminationOperation,
            result.Snapshot.Status,
            commandStopwatch.Elapsed);
        if (result.Decision != InstanceDecision.Final)
            OrcaCoreEphemeralDiagnostics.RecordTerminalLifecycle(result.Snapshot.DefinitionId, result.Snapshot.Status);
        return result.Decision == InstanceDecision.Terminate
            ? global::OrcaCore.WorkflowTerminationStatus.Terminated
            : global::OrcaCore.WorkflowTerminationStatus.AlreadyTerminal;
    }

    internal async Task<EphemeralWorkflowInstanceSnapshot> TerminateInstanceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        _ = await RequestTerminationAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return instanceRegistry.TryGet(instanceId, out var registeredInstance) &&
               registeredInstance is IWorkflowInstance instance
            ? instance.GetPublishedSnapshot()
            : throw new WorkflowRoutingException(
                $"No workflow instance exists for instance id '{instanceId}'.");
    }

    /// <summary>
    /// Removes one terminal instance and its saga runtime state from process memory.
    /// Returns false when the instance is unknown; throws when it is still active.
    /// </summary>
    internal bool EvictInstance(InstanceId instanceId)
    {
        if (!instanceRegistry.TryGet(instanceId, out var registeredInstance) ||
            registeredInstance is not IWorkflowInstance instance)
        {
            return false;
        }

        var snapshot = instance.ToSnapshot();
        if (!LifecycleMachine.TerminalStatuses.Contains(snapshot.Status))
        {
            throw new WorkflowLifecycleException(
                $"Workflow instance '{instanceId}' is '{snapshot.Status}' and cannot be evicted before " +
                "reaching a terminal status.");
        }

        return instance.Lifetime.TryRetire();
    }

    /// <summary>
    /// Removes every terminal instance from process memory.
    /// </summary>
    internal int EvictTerminalInstances()
    {
        var purged = 0;
        foreach (var registered in instanceRegistry.List())
        {
            if (registered is not IWorkflowInstance instance)
            {
                continue;
            }

            var snapshot = instance.ToSnapshot();
            if (!LifecycleMachine.TerminalStatuses.Contains(snapshot.Status))
            {
                continue;
            }

            if (instance.Lifetime.TryRetire())
            {
                purged++;
            }

            IndexSnapshot(snapshot);
        }

        OrcaCoreEphemeralDiagnostics.RefreshStatistics(CurrentSnapshots());
        return purged;
    }

    internal EphemeralOperatorStatistics GetOperatorStatistics() =>
        OrcaCoreEphemeralDiagnostics.CaptureStatistics(CurrentSnapshots());

    private static WorkflowErrorDetails ToWorkflowError(Exception exception, string stepPath, DateTimeOffset occurredAt)
    {
        return new WorkflowErrorDetails(
            exception.GetType().Name,
            exception.Message,
            stepPath,
            occurredAt);
    }

    /// <summary>
    /// Resolves one active wait by event name and correlation, then delivers the event to it.
    /// </summary>
    internal async Task<EphemeralWorkflowInstanceSnapshot> RaiseEventByCorrelationCoreAsync<TState>(
        EventEnvelope envelope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ValidateEventEnvelope(envelope);
        cancellationToken.ThrowIfCancellationRequested();

        var candidateIds = routingIndex.FindCandidates(envelope);
        if (candidateIds.Count == 0)
        {
            throw new WorkflowRoutingException(
                $"No active wait exists for event '{envelope.EventContract.EventName}' version " +
                $"'{envelope.EventContract.Version}' and correlation '{envelope.CorrelationId}'.");
        }

        var matches = instanceRegistry.GetMany(candidateIds)
            .OfType<WorkflowInstance<TState>>()
            .Where(instance => instance.HasActiveWait(envelope))
            .ToArray();

        if (matches.Length == 0)
        {
            throw new WorkflowRoutingException(
                $"No active wait exists for event '{envelope.EventContract.EventName}' version " +
                $"'{envelope.EventContract.Version}' and correlation '{envelope.CorrelationId}'.");
        }

        if (matches.Length > 1)
        {
            throw new WorkflowRoutingException(
                $"Correlation-targeted delivery for event '{envelope.EventContract.EventName}' version " +
                $"'{envelope.EventContract.Version}' and correlation " +
                $"'{envelope.CorrelationId}' is ambiguous; the correlation route requires exactly one active wait.");
        }

        return await RaiseEventCoreAsync<TState>(
            matches[0].InstanceId,
            envelope,
            cancellationToken).ConfigureAwait(false);
    }

    private void IndexSnapshot(EphemeralWorkflowInstanceSnapshot snapshot)
    {
        routingIndex.IndexSnapshot(snapshot);
    }

    private EphemeralWorkflowInstanceSnapshot CommitSnapshot(EphemeralWorkflowInstanceSnapshot snapshot)
    {
        if (!instanceRegistry.TryGet(snapshot.InstanceId, out var registered) ||
            registered is not IWorkflowInstance instance || !instance.Lifetime.TryOwn(out var ownership))
            return snapshot;
        using (ownership)
        {
            instance.PublishState();
            IndexSnapshot(snapshot);
            OrcaCoreEphemeralDiagnostics.RefreshStatistics(CurrentSnapshots());
            InstanceCommitted?.Invoke(snapshot.InstanceId);
            return snapshot;
        }
    }

    internal bool TryAcceptStart(InstanceId instanceId, CancellationToken callerToken)
        => TryGetFacadeInstance(instanceId, out var instance) && instance!.Lifetime.TryAccept(callerToken);

    internal Task AbortProvisionalStartAsync(InstanceId instanceId) =>
        TryGetFacadeInstance(instanceId, out var instance)
            ? AbortProvisionalStartAsync(instance!) : Task.CompletedTask;

    private async Task AbortProvisionalStartAsync(IWorkflowInstance instance)
    {
        if (!instance.Lifetime.TryBeginAbort()) return;
        try { instance.SignalCancellation(); }
        catch (Exception) { /* A failing cancellation callback cannot prevent the independent abort fence. */ }
        var transitioned = false;
        await executionLane.RunAsync(instance.InstanceId, _ =>
        {
            if (!LifecycleMachine.TerminalStatuses.Contains(instance.ToSnapshot().Status))
            {
                var fenced = instance.Terminate(timeProvider.GetUtcNow());
                transitioned = true;
                try { CommitSnapshot(fenced); }
                catch (Exception) { /* A notification failure cannot replace the original start error. */ }
            }
            return Task.CompletedTask;
        }, CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (transitioned) OrcaCoreEphemeralDiagnostics.RecordProvisionalAbort(instance.ToSnapshot().DefinitionId);
        }
        finally { instance.Lifetime.Abort(); }
    }

    private void RemoveReleasedInstance(IWorkflowInstance instance)
    {
        try
        {
            timerService.CancelInstance(instance.InstanceId);
            IndexSnapshot(instance.ToSnapshot());
        }
        finally
        {
            instanceRegistry.Remove(instance.InstanceId);
            OrcaCoreEphemeralDiagnostics.RefreshStatistics(CurrentSnapshots());
            OrcaCoreEphemeralDiagnostics.RecordOwnershipReleased(instance.ToSnapshot().DefinitionId, instance.Lifetime.IsAccepted);
        }
    }

    private EphemeralWorkflowInstanceSnapshot[] CurrentSnapshots() =>
        instanceRegistry.List()
            .OfType<IWorkflowInstance>()
            .Select(instance => instance.GetPublishedSnapshot())
            .ToArray();

    internal bool TryGetFacadeInstance(
        InstanceId instanceId,
        out IWorkflowInstance? instance)
    {
        if (instanceRegistry.TryGet(instanceId, out var registered) &&
            registered is IWorkflowInstance workflowInstance)
        {
            instance = workflowInstance;
            return true;
        }

        instance = null;
        return false;
    }

    private static void ValidateEventEnvelope(EventEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope.EventId);

        if (string.IsNullOrWhiteSpace(envelope.EventContract.EventName.Value))
        {
            throw new ArgumentException("EventName must not be empty.", nameof(envelope));
        }

        if (string.IsNullOrWhiteSpace(envelope.CorrelationId.Value))
        {
            throw new ArgumentException("CorrelationId must not be empty.", nameof(envelope));
        }

        if (envelope.OccurredAt == default)
        {
            throw new ArgumentException("OccurredAt must not be the default value.", nameof(envelope));
        }

    }

}
