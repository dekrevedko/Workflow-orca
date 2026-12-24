using OrcaCore.Core.Compilation;
using System.Reflection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Definitions;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Core.Internal;
using OrcaCore.Internal;
using ProjectionSnapshot = OrcaCore.Abstractions.Providers.WorkflowProjectionSnapshot;
using ProjectionActiveWaitSnapshot = OrcaCore.Abstractions.Providers.WorkflowProjectionActiveWaitSnapshot;

namespace OrcaCore.Engine.Durable;

internal sealed class DurableFacadeNotificationHub : IWorkflowRuntimeObserver, IDisposable
{
    private CancellationTokenSource? lifetime;
    internal CancellationToken Stopping { get; }

    internal DurableFacadeNotificationHub(CancellationToken applicationStopping = default)
    {
        lifetime = applicationStopping.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(applicationStopping)
            : new CancellationTokenSource();
        Stopping = lifetime.Token;
    }

    public void Dispose()
    {
        using var source = Interlocked.Exchange(ref lifetime, null);
        source?.Cancel();
    }

    internal event Action<InstanceId>? InstanceCommitted;

    public ValueTask OnCommandCompletedAsync(
        WorkflowRuntimeObservation observation,
        CancellationToken cancellationToken)
    {
        if (observation.Outcome == DurableCommandOutcome.Committed)
        {
            InstanceCommitted?.Invoke(observation.InstanceId);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask OnProviderCommitFailedAsync(
        WorkflowProviderCommitFailureObservation observation,
        CancellationToken cancellationToken)
    {
        // The facade hub wakes committed-instance waiters only; provider failures are owned by
        // the hosting telemetry observer. Keeping this explicit prevents future observers from
        // silently inheriting a default no-op for a required runtime signal.
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }
}

internal sealed partial class DurableWorkflowDefinitionRegistry : IWorkflowDefinitionRegistry
{
    private static readonly TimeSpan OutputRecheckInterval = TimeSpan.FromSeconds(1);
    private static readonly MethodInfo StartRuntimeMethod = typeof(DurableWorkflowRuntime)
        .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
        .Single(method =>
            method.Name == "StartOrGetForFacadeAsync" &&
            method.IsGenericMethodDefinition &&
            method.GetParameters().Length == 6 &&
            method.GetParameters()[1].ParameterType == typeof(DefinitionId));

    private readonly object gate = new();
    private readonly object catalogGate = new();
    private readonly WorkflowContractSet localContracts = new();
    private ContractMismatch? BindContracts(IReadOnlyList<WorkflowContractCandidate> batch) =>
        runtime.Contracts is { } installed ? installed.Install(batch) : localContracts.Bind(batch);

    private bool CanDispatch(object definition) =>
        hasWorkflowEventDispatcher && runtime.Contracts?.CanPublish(definition) != false;
    private readonly Dictionary<DefinitionKey, Registration> registrations = [];
    private readonly Dictionary<string, StartBinding> starts = new(StringComparer.Ordinal);
    private readonly DurableWorkflowRuntime runtime;
    private readonly IWorkflowProjectionStore projectionStore;
    private readonly IWorkflowEventStore eventStore;
    private readonly DurableCommandProcessor commandProcessor;
    private readonly DurableFacadeNotificationHub notifications;
    private readonly TimeProvider timeProvider;
    private readonly IReadOnlySet<string> configuredResourcePools;
    private readonly bool hasWorkflowEventDispatcher;

    public DurableWorkflowDefinitionRegistry(
        DurableWorkflowRuntime runtime,
        IWorkflowProjectionStore projectionStore,
        IWorkflowEventStore eventStore,
        DurableCommandProcessor commandProcessor,
        DurableFacadeNotificationHub notifications,
        TimeProvider timeProvider,
        IEnumerable<ResourcePoolName>? configuredResourcePools = null,
        bool hasWorkflowEventDispatcher = false)
    {
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.projectionStore = projectionStore ?? throw new ArgumentNullException(nameof(projectionStore));
        this.eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        this.commandProcessor = commandProcessor ?? throw new ArgumentNullException(nameof(commandProcessor));
        this.notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.configuredResourcePools = (configuredResourcePools ?? [])
            .Select(pool => pool.Value)
            .ToHashSet(StringComparer.Ordinal);
        this.hasWorkflowEventDispatcher = hasWorkflowEventDispatcher;
    }

    public WorkflowRegistrationResult<EphemeralDefinitionHandle<TInput>> Register<TInput>(
        EphemeralWorkflowDefinition<TInput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new WorkflowRegistrationResult<EphemeralDefinitionHandle<TInput>>.HostIncompatible(
            new DefinitionHostCompatibilityFailure.EngineModeMismatch(
                WorkflowMode.Durable,
                WorkflowMode.Ephemeral));
    }

    public WorkflowRegistrationResult<EphemeralDefinitionHandle<TInput, TOutput>> Register<TInput, TOutput>(
        EphemeralWorkflowDefinition<TInput, TOutput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new WorkflowRegistrationResult<EphemeralDefinitionHandle<TInput, TOutput>>.HostIncompatible(
            new DefinitionHostCompatibilityFailure.EngineModeMismatch(
                WorkflowMode.Durable,
                WorkflowMode.Ephemeral));
    }

    public WorkflowRegistrationResult<DurableDefinitionHandle<TInput>> Register<TInput>(
        DurableWorkflowDefinition<TInput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return RegisterCore(
            definition,
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeDefinition(definition),
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeStateType(definition),
            () => global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DurableDefinitionHandle<TInput>(
                definition.DefinitionId,
                definition.DefinitionVersion,
                definition.DefinitionFingerprint,
                (input, key, token) => StartAsync(definition, input, key, token),
                (instanceId, token) => GetInstanceAsync(
                    definition.DefinitionId,
                    definition.DefinitionVersion,
                    instanceId,
                    token)));
    }

    public WorkflowRegistrationResult<DurableDefinitionHandle<TInput, TOutput>> Register<TInput, TOutput>(
        DurableWorkflowDefinition<TInput, TOutput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return RegisterCore(
            definition,
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeDefinition(definition),
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeStateType(definition),
            () => global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DurableDefinitionHandle<TInput, TOutput>(
                definition.DefinitionId,
                definition.DefinitionVersion,
                definition.DefinitionFingerprint,
                (input, key, token) => StartAsync<TInput, TOutput>(definition, input, key, token),
                (instanceId, token) => GetInstanceAsync<TOutput>(
                    definition.DefinitionId,
                    definition.DefinitionVersion,
                    instanceId,
                    token)));
    }

    public EphemeralDefinitionHandle<TInput> GetRequiredHandle<TInput>(
        EphemeralWorkflowRef<TInput> reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return GetRequiredHandleCore<EphemeralDefinitionHandle<TInput>>(
            reference.DefinitionId,
            reference.DefinitionVersion,
            reference.DefinitionFingerprint,
            reference.RuntimeStateType, reference.ContractProof);
    }

    public EphemeralDefinitionHandle<TInput, TOutput> GetRequiredHandle<TInput, TOutput>(
        EphemeralWorkflowRef<TInput, TOutput> reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return GetRequiredHandleCore<EphemeralDefinitionHandle<TInput, TOutput>>(
            reference.DefinitionId,
            reference.DefinitionVersion,
            reference.DefinitionFingerprint,
            reference.RuntimeStateType, reference.ContractProof);
    }

    public DurableDefinitionHandle<TInput> GetRequiredHandle<TInput>(
        DurableWorkflowRef<TInput> reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return GetRequiredHandleCore<DurableDefinitionHandle<TInput>>(
            reference.DefinitionId,
            reference.DefinitionVersion,
            reference.DefinitionFingerprint,
            reference.RuntimeStateType, reference.ContractProof);
    }

    public DurableDefinitionHandle<TInput, TOutput> GetRequiredHandle<TInput, TOutput>(
        DurableWorkflowRef<TInput, TOutput> reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return GetRequiredHandleCore<DurableDefinitionHandle<TInput, TOutput>>(
            reference.DefinitionId,
            reference.DefinitionVersion,
            reference.DefinitionFingerprint,
            reference.RuntimeStateType, reference.ContractProof);
    }

    private WorkflowRegistrationResult<THandle> RegisterCore<THandle>(
        object publicDefinition,
        object runtimeDefinition,
        Type stateType,
        Func<THandle> createHandle)
        where THandle : class
    {
        var definitionType = publicDefinition.GetType();
        var definitionId = (DefinitionId)definitionType
            .GetProperty(nameof(DurableWorkflowDefinition<object>.DefinitionId))!
            .GetValue(publicDefinition)!;
        var definitionVersion = (DefinitionVersion)definitionType
            .GetProperty(nameof(DurableWorkflowDefinition<object>.DefinitionVersion))!
            .GetValue(publicDefinition)!;
        var fingerprint = (DefinitionFingerprint)definitionType
            .GetProperty(nameof(DurableWorkflowDefinition<object>.DefinitionFingerprint))!
            .GetValue(publicDefinition)!;
        var key = new DefinitionKey(definitionId, definitionVersion);
        if (ContainsPublish(runtimeDefinition) && !CanDispatch(runtimeDefinition))
        {
            return new WorkflowRegistrationResult<THandle>.HostIncompatible(
                new DefinitionHostCompatibilityFailure.MissingWorkflowEventDispatcher());
        }

        var missing = MissingDurablePools(runtimeDefinition);
        if (missing.Count > 0)
        {
            return new WorkflowRegistrationResult<THandle>.HostIncompatible(
                new DefinitionHostCompatibilityFailure.MissingDurableResourcePools(missing));
        }

        if (ResourceFailure(runtimeDefinition) is { } resourceFailure)
            return new WorkflowRegistrationResult<THandle>.HostIncompatible(resourceFailure);

        lock (catalogGate)
        {
            EnsureCatalogInstalled();
            if (registrations.TryGetValue(key, out var existing))
            {
                if (WorkflowContractSet.Same(existing.Manifest, WorkflowContractSet.Manifest(runtimeDefinition)) &&
                    existing.Resolve<THandle>(fingerprint, stateType) is { } registered)
                {
                    runtime.Contracts?.Set.Verify(definitionId.Value, definitionVersion.Value);
                    return new WorkflowRegistrationResult<THandle>.Registered(registered);
                }

                WorkflowContractSet.ReportMismatch(existing.Manifest, runtimeDefinition);
                OrcaCoreDurableDiagnostics.RecordRegistrationConflict();
                return new WorkflowRegistrationResult<THandle>.Conflict(
                    global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionRegistrationConflict(
                        definitionId,
                        definitionVersion,
                        existing.Fingerprint,
                        fingerprint));
            }

            var candidate = Candidate(definitionId.Value, definitionVersion.Value,
                fingerprint.Value, runtimeDefinition);
            if (!(runtime.Contracts?.Set ?? localContracts).Contains(candidate) &&
                BindContracts([candidate]) is { } conflict)
            {
                if (ResourceFailure(runtimeDefinition, conflict.Path) is { } failure)
                    return new WorkflowRegistrationResult<THandle>.HostIncompatible(failure);
                System.Diagnostics.Trace.TraceWarning(conflict.Diagnostic);
                OrcaCoreDurableDiagnostics.RecordRegistrationConflict();
                return new WorkflowRegistrationResult<THandle>.Conflict(
                    global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionRegistrationConflict(
                        definitionId, definitionVersion, new DefinitionFingerprint(conflict.Fingerprint), fingerprint));
            }

            runtime.RegisterDefinition(publicDefinition);
            var handle = createHandle();
            registrations.Add(key, new Registration(handle!, WorkflowContractSet.Manifest(runtimeDefinition), fingerprint, stateType));
            return new WorkflowRegistrationResult<THandle>.Registered(handle);
        }
    }

    private THandle GetRequiredHandleCore<THandle>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint,
        Type stateType, object? proof)
        where THandle : class
    {
        lock (catalogGate)
        {
            EnsureCatalogInstalled();
            if (registrations.TryGetValue(
                    new DefinitionKey(definitionId, definitionVersion),
                    out var registration) &&
                WorkflowContractSet.Same(registration.Manifest, proof) &&
                registration.Resolve<THandle>(definitionFingerprint, stateType) is { } handle)
            {
                runtime.Contracts?.Set.Verify(definitionId.Value, definitionVersion.Value);
                return handle;
            }
        }

        throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionNotRegistered(
            definitionId,
            definitionVersion,
            definitionFingerprint);
    }

    private async ValueTask<WorkflowStartResult<WorkflowInstanceHandle>> StartAsync<TInput>(
        DurableWorkflowDefinition<TInput> definition,
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken)
    {
        var started = await StartCoreAsync(
            definition.DefinitionId,
            definition.DefinitionVersion,
            definition.DefinitionFingerprint,
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeStateType(definition),
            input,
            idempotencyKey,
            cancellationToken).ConfigureAwait(false);
        return started.Conflict is not null
            ? new WorkflowStartResult<WorkflowInstanceHandle>.Conflict(started.Conflict)
            : new WorkflowStartResult<WorkflowInstanceHandle>.Accepted(
                CreateInstanceHandle(started.Binding!),
                started.WasExisting);
    }

    private async ValueTask<WorkflowStartResult<WorkflowInstanceHandle<TOutput>>> StartAsync<TInput, TOutput>(
        DurableWorkflowDefinition<TInput, TOutput> definition,
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken)
    {
        var started = await StartCoreAsync(
            definition.DefinitionId,
            definition.DefinitionVersion,
            definition.DefinitionFingerprint,
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeStateType(definition),
            input,
            idempotencyKey,
            cancellationToken).ConfigureAwait(false);
        return started.Conflict is not null
            ? new WorkflowStartResult<WorkflowInstanceHandle<TOutput>>.Conflict(started.Conflict)
            : new WorkflowStartResult<WorkflowInstanceHandle<TOutput>>.Accepted(
                CreateInstanceHandle<TOutput>(started.Binding!),
                started.WasExisting);
    }

    private async ValueTask<StartCoreResult> StartCoreAsync<TInput>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint,
        Type stateType,
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(idempotencyKey);
        runtime.Contracts?.Set.Verify(definitionId.Value, definitionVersion.Value);
        var captured = DurableStartInput.Capture(input);
        var inputFingerprint = captured.Fingerprint;

        // The provider arbitrates same-key creation. Never hold a facade lock
        // across driver execution, which can await arbitrary business work.
        lock (gate)
        {
            if (starts.TryGetValue(idempotencyKey.Value, out var existing))
            {
                if (existing.DefinitionId.Equals(definitionId) &&
                    existing.DefinitionVersion.Equals(definitionVersion) &&
                    existing.DefinitionFingerprint.Equals(definitionFingerprint) &&
                    existing.InputSchemaDigest == captured.Payload.SchemaDigest &&
                    existing.InputFingerprint.Equals(inputFingerprint))
                {
                    return new StartCoreResult(
                        new InstanceBinding(
                            existing.InstanceId,
                            existing.DefinitionId,
                            existing.DefinitionVersion,
                            existing.DefinitionFingerprint,
                            stateType),
                        true,
                        null);
                }

                return new StartCoreResult(
                    null,
                    false,
                    global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.StartIdempotencyConflict(
                        idempotencyKey,
                        existing.DefinitionId,
                        existing.DefinitionVersion,
                        existing.DefinitionFingerprint,
                        existing.InputFingerprint,
                        definitionId,
                        definitionVersion,
                        definitionFingerprint,
                        inputFingerprint));
            }
        }

        var task = (Task)StartRuntimeMethod
            .MakeGenericMethod(stateType)
            .Invoke(
                runtime,
                [
                    idempotencyKey.Value,
                    definitionId,
                    definitionVersion,
                    definitionFingerprint,
                    captured,
                    cancellationToken
                ])!;
        await task.ConfigureAwait(false);
        var result = (DurableFacadeStartResult)task.GetType().GetProperty("Result")!.GetValue(task)!;
        if (result.ConflictingBinding is { } conflict)
        {
            return new StartCoreResult(
                null,
                false,
                global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.StartIdempotencyConflict(
                    idempotencyKey,
                    conflict.DefinitionId,
                    conflict.DefinitionVersion,
                    conflict.DefinitionFingerprint,
                    conflict.InputFingerprint,
                    definitionId,
                    definitionVersion,
                    definitionFingerprint,
                    inputFingerprint));
        }

        if (result.ConflictingPendingIntent is { } pendingConflict)
        {
            return new StartCoreResult(
                null,
                false,
                global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter
                    .PendingStartIdempotencyConflict(
                        idempotencyKey,
                        pendingConflict,
                        definitionId,
                        definitionVersion,
                        definitionFingerprint,
                        inputFingerprint));
        }

        var binding = new InstanceBinding(
            result.InstanceId ?? throw new InvalidOperationException(
                "A successful durable start did not return an instance identity."),
            definitionId,
            definitionVersion,
            definitionFingerprint,
            stateType);
        lock (gate)
        {
            starts[idempotencyKey.Value] = new StartBinding(
                result.InstanceId,
                definitionId,
                definitionVersion,
                definitionFingerprint,
                inputFingerprint,
                captured.Payload.SchemaDigest!);
        }

        return new StartCoreResult(binding, !result.Created, null);
    }

    private async ValueTask<WorkflowInstanceHandle> GetInstanceAsync(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        var binding = await RequireInstanceAsync(
            definitionId,
            definitionVersion,
            instanceId,
            cancellationToken).ConfigureAwait(false);
        return CreateInstanceHandle(binding);
    }

    private async ValueTask<WorkflowInstanceHandle<TOutput>> GetInstanceAsync<TOutput>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        var binding = await RequireInstanceAsync(
            definitionId,
            definitionVersion,
            instanceId,
            cancellationToken).ConfigureAwait(false);
        return CreateInstanceHandle<TOutput>(binding);
    }

    private async ValueTask<InstanceBinding> RequireInstanceAsync(
        DefinitionId expectedId,
        DefinitionVersion expectedVersion,
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        runtime.Contracts?.Set.Verify(expectedId.Value, expectedVersion.Value);
        var projected = await projectionStore.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        var snapshot = projected.HasValue
            ? projected.Value
            :
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.InstanceNotFound(instanceId);
        if (!snapshot.DefinitionId.Equals(expectedId) ||
            !snapshot.DefinitionVersion.Equals(expectedVersion))
        {
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.InstanceDefinitionMismatch(
                instanceId,
                expectedId,
                snapshot.DefinitionId);
        }

        Registration registration;
        lock (catalogGate)
        {
            registration = registrations[new DefinitionKey(expectedId, expectedVersion)];
        }

        return new InstanceBinding(
            instanceId,
            expectedId,
            expectedVersion,
            registration.Fingerprint,
            registration.StateType);
    }

    private WorkflowInstanceHandle CreateInstanceHandle(InstanceBinding binding) =>
        global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.InstanceHandle(
            binding.InstanceId,
            token => GetSnapshotAsync(binding, token),
            (requestedType, token) => GetStateAsync(binding, requestedType, token),
            token => RequestCancellationAsync(binding, token),
            token => TerminateAsync(binding, token));

    private WorkflowInstanceHandle<TOutput> CreateInstanceHandle<TOutput>(InstanceBinding binding) =>
        global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.InstanceHandle(
            binding.InstanceId,
            token => GetSnapshotAsync(binding, token),
            (requestedType, token) => GetStateAsync(binding, requestedType, token),
            token => RequestCancellationAsync(binding, token),
            token => TerminateAsync(binding, token),
            token => GetOutputAsync<TOutput>(binding, token),
            token => WaitForOutputAsync<TOutput>(binding, token));

    private async ValueTask<global::OrcaCore.WorkflowInstanceSnapshot> GetSnapshotAsync(
        InstanceBinding binding,
        CancellationToken cancellationToken)
    {
        var snapshot = await GetProjectionAsync(binding.InstanceId, cancellationToken).ConfigureAwait(false);
        var startedAt = await GetStartedAtAsync(binding, cancellationToken).ConfigureAwait(false);
        CheckpointWrite? checkpoint = null;
        DurableExecutionEnvelopeV2? envelope = null;
        while (snapshot.ActiveWaits.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            checkpoint = await GetCheckpointAsync(binding.InstanceId, cancellationToken).ConfigureAwait(false);
            // A checkpoint may trail a projection after a non-checkpointing commit.
            // A newer checkpoint cannot describe the waits in the earlier projection.
            if (snapshot.StreamVersion is { } version && checkpoint.StreamVersion.Value <= version)
                break;

            var current = await GetProjectionAsync(binding.InstanceId, cancellationToken).ConfigureAwait(false);
            if (snapshot.StreamVersion is null && current.StreamVersion is null &&
                current.Status == snapshot.Status && current.ActiveWaits.SequenceEqual(snapshot.ActiveWaits))
                break; // Older projections have no revision. Verify the wait set around the read.
            if (snapshot.StreamVersion is { } previous && current.StreamVersion <= previous)
                throw new InvalidDataException("The durable projection trails its committed checkpoint.");
            snapshot = current;
        }
        if (snapshot.ActiveWaits.Count > 0)
            envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint!.Payload);
        var terminal = IsTerminal(snapshot.Status);

        return new global::OrcaCore.WorkflowInstanceSnapshot(
            snapshot.InstanceId,
            WorkflowMode.Durable,
            snapshot.DefinitionId,
            snapshot.DefinitionVersion,
            binding.DefinitionFingerprint,
            snapshot.Status,
            startedAt,
            terminal ? snapshot.UpdatedAt : null,
            string.IsNullOrWhiteSpace(snapshot.EndOutcomeName)
                ? null
                : WorkflowOutcomeName.Create(snapshot.EndOutcomeName),
            await ReadFailureAsync(snapshot, cancellationToken).ConfigureAwait(false),
            snapshot.ActiveWaits
                .Select(wait => MapWait(wait, checkpoint!, envelope!))
                .OfType<global::OrcaCore.ActiveWaitSnapshot>()
                .ToArray());
    }

    private async ValueTask<DateTimeOffset> GetStartedAtAsync(InstanceBinding binding, CancellationToken cancellationToken)
    {
        if (binding.ReadStartedAt() is { } cached) return cached;
        // Checkpoints may omit aggregate dates and a summary may already have drifted.
        // Resolve the immutable origin once per handle without changing command/driver paths.
        var history = await eventStore.LoadTailAsync(new WorkflowStreamId(binding.InstanceId), StreamVersion.Empty,
            cancellationToken).ConfigureAwait(false);
        if (history.FirstOrDefault() is not WorkflowStartedEvent start ||
            !start.InstanceId.Equals(binding.InstanceId) || !start.DefinitionId.Equals(binding.DefinitionId) ||
            !start.DefinitionVersion.Equals(binding.DefinitionVersion) || history.Skip(1).Any(fact => fact is WorkflowStartedEvent))
            throw new InvalidDataException("The durable instance has no unique bound start event.");
        return binding.RememberStartedAt(start.OccurredAt);
    }

    private async ValueTask<object?> GetStateAsync(
        InstanceBinding binding,
        Type requestedType,
        CancellationToken cancellationToken)
    {
        if (requestedType != binding.StateType)
        {
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.StateTypeMismatch(
                binding.InstanceId,
                binding.StateType,
                requestedType);
        }

        var checkpoint = await eventStore.LoadCheckpointAsync(binding.InstanceId, cancellationToken).ConfigureAwait(false);
        if (!checkpoint.HasValue)
        {
            _ = await GetProjectionAsync(binding.InstanceId, cancellationToken).ConfigureAwait(false);
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.StateUnavailable(binding.InstanceId);
        }

        var readable = RequireReadableCheckpoint(checkpoint, binding.InstanceId);
        var envelope = DurableExecutionEnvelopeV2.Deserialize(readable.Payload);
        VerifyCheckpoint(binding, envelope);
        return CoreWorkflowValueCodec.Deserialize(envelope.StatePayload, requestedType);
    }

    private async ValueTask<WorkflowCancellationRequestStatus> RequestCancellationAsync(
        InstanceBinding binding,
        CancellationToken cancellationToken)
    {
        var result = await commandProcessor.ProcessAsync(
            new CancelWorkflowCommand
            {
                CommandId = DurableCancellationIdentity.For(binding.InstanceId, DurableCancellationOrigin.Independent),
                InstanceId = binding.InstanceId,
                RequestedAt = timeProvider.GetUtcNow()
            },
            cancellationToken).ConfigureAwait(false);
        if (result.Outcome == DurableCommandOutcome.Conflict)
        {
            throw new WorkflowConcurrencyException(
                result.Message ?? "Cancellation request conflicted with another durable mutation.");
        }

        var status = result.LifecycleDisposition switch
        {
            DurableLifecycleDisposition.CancellationRequested =>
                WorkflowCancellationRequestStatus.Requested,
            DurableLifecycleDisposition.CancellationAlreadyRequested =>
                WorkflowCancellationRequestStatus.AlreadyRequested,
            DurableLifecycleDisposition.AlreadyTerminal =>
                WorkflowCancellationRequestStatus.AlreadyTerminal,
            _ => throw new WorkflowLifecycleException(
                "The durable cancellation command did not produce a lifecycle disposition.")
        };

        if (status != WorkflowCancellationRequestStatus.AlreadyTerminal)
        {
            _ = await runtime.DriveAsync(binding.InstanceId, cancellationToken).ConfigureAwait(false);
        }

        return status;
    }

    private async ValueTask<WorkflowTerminationStatus> TerminateAsync(
        InstanceBinding binding,
        CancellationToken cancellationToken)
    {
        var result = await commandProcessor.ProcessAsync(
            new TerminateWorkflowCommand
            {
                CommandId = CommandId.New(),
                InstanceId = binding.InstanceId,
                RequestedAt = timeProvider.GetUtcNow()
            },
            cancellationToken).ConfigureAwait(false);
        if (result.Outcome == DurableCommandOutcome.Conflict)
        {
            throw new WorkflowConcurrencyException(
                result.Message ?? "Termination conflicted with another durable mutation.");
        }

        return result.LifecycleDisposition switch
        {
            DurableLifecycleDisposition.Terminated => WorkflowTerminationStatus.Terminated,
            DurableLifecycleDisposition.AlreadyTerminal => WorkflowTerminationStatus.AlreadyTerminal,
            _ => throw new WorkflowLifecycleException(
                "The durable termination command did not produce a lifecycle disposition.")
        };
    }

    private async ValueTask<WorkflowOutputResult<TOutput>> GetOutputAsync<TOutput>(
        InstanceBinding binding,
        CancellationToken cancellationToken)
    {
        var snapshot = await GetProjectionAsync(binding.InstanceId, cancellationToken).ConfigureAwait(false);
        if (!IsTerminal(snapshot.Status))
        {
            return new WorkflowOutputResult<TOutput>.Pending();
        }

        if (snapshot.Status == WorkflowInstanceStatus.Completed &&
            await GetEnvelopeAsync(binding.InstanceId, cancellationToken).ConfigureAwait(false) is { Output: { } output } envelope)
        {
            VerifyCheckpoint(binding, envelope);
            var detached = (TOutput)CoreWorkflowValueCodec.Deserialize(output.Payload, typeof(TOutput))!;
            return new WorkflowOutputResult<TOutput>.Available(detached);
        }

        return new WorkflowOutputResult<TOutput>.Unavailable(
            snapshot.Status,
            await ReadFailureAsync(snapshot, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<TOutput> WaitForOutputAsync<TOutput>(
        InstanceBinding binding,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, notifications.Stopping);
        var token = lifetime.Token;
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCommitted(InstanceId instanceId)
        {
            if (instanceId.Equals(binding.InstanceId))
            {
                Volatile.Read(ref signal).TrySetResult();
            }
        }

        notifications.InstanceCommitted += OnCommitted;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var output = await GetOutputAsync<TOutput>(binding, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                switch (output)
                {
                    case WorkflowOutputResult<TOutput>.Available available:
                        return available.Output;
                    case WorkflowOutputResult<TOutput>.Unavailable unavailable:
                        throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.OutputUnavailable(unavailable.Status, unavailable.Failure);
                }

                // A remote commit has no local hint. A one-shot timer and matching local
                // hints share this signal so a slow read cannot accumulate refreshes.
                using var timer = timeProvider.CreateTimer(
                    static state => ((TaskCompletionSource)state!).TrySetResult(),
                    signal, OutputRecheckInterval, Timeout.InfiniteTimeSpan);
                await signal.Task.WaitAsync(token).ConfigureAwait(false);

                // Publish the next signal before reading again. A hint that selected the
                // previous signal is covered by the next authoritative read.
                Interlocked.Exchange(ref signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }
        }
        catch (OperationCanceledException error) when (error.CancellationToken == token && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
        finally
        {
            notifications.InstanceCommitted -= OnCommitted;
        }
    }

    private async ValueTask<ProjectionSnapshot> GetProjectionAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        var projected = await projectionStore.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return projected.HasValue
            ? projected.Value
            :
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.InstanceNotFound(instanceId);
    }

    private async ValueTask<DurableExecutionEnvelopeV2> GetEnvelopeAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        var checkpoint = await GetCheckpointAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
    }

    private async ValueTask<CheckpointWrite> GetCheckpointAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        var checkpoint = await eventStore.LoadCheckpointAsync(instanceId, cancellationToken).ConfigureAwait(false);
        return RequireReadableCheckpoint(checkpoint, instanceId);
    }

    private static CheckpointWrite RequireReadableCheckpoint(Option<CheckpointWrite> checkpoint, InstanceId instanceId)
    {
        if (!checkpoint.HasValue ||
            !string.Equals(
                checkpoint.Value.ContentType,
                DurableExecutionEnvelopeV2.ContentType,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Workflow instance '{instanceId}' has no readable committed state checkpoint.");
        }

        return checkpoint.Value;
    }

    private static IReadOnlyList<ResourcePoolName> RequiredDurablePools(object runtimeDefinition)
    {
        var metadata = runtimeDefinition as WorkflowDefinitionRuntimeMetadata ??
            throw new InvalidOperationException(
                $"Runtime definition '{runtimeDefinition.GetType().FullName}' does not expose runtime metadata.");
        return metadata.RequiredDurablePools;
    }

    private static bool ContainsPublish(object runtimeDefinition)
    {
        var metadata = runtimeDefinition as WorkflowDefinitionRuntimeMetadata ??
            throw new InvalidOperationException(
                $"Runtime definition '{runtimeDefinition.GetType().FullName}' does not expose runtime metadata.");
        return metadata.ContainsPublish;
    }

    private global::OrcaCore.ActiveWaitSnapshot? MapWait(
        ProjectionActiveWaitSnapshot wait,
        CheckpointWrite checkpoint,
        DurableExecutionEnvelopeV2 envelope)
    {
        var obligation = envelope.OwnedObligations.SingleOrDefault(candidate =>
            candidate.Kind == DurableOwnedObligationKind.Wait &&
            string.Equals(candidate.ObligationId, wait.WaitId.ToString(), StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(obligation?.AuthoredPath))
        {
            // Provider projections also contain internal resource-admission waits. Only
            // waits authored through the application contract belong in the public view.
            return null;
        }

        var checkpointWait = checkpoint.RuntimeState.ActiveWaits.SingleOrDefault(candidate =>
            candidate.WaitId.Equals(wait.WaitId));
        var deadline = checkpointWait?.TimeoutTimerId is { } timeoutTimerId
            ? checkpoint.RuntimeState.ActiveTimers
                .SingleOrDefault(timer => timer.TimerId.Equals(timeoutTimerId))
                ?.FireAt
            : null;

        if (checkpointWait?.Subscription is { } subscription)
        {
            var bound = runtime.ResolvePlan(envelope.PlanBinding.DefinitionId, envelope.PlanBinding.DefinitionVersion)?.Subscriptions
                .SingleOrDefault(s => s.BindingDigest == subscription.BindingDigest);
            var members = bound?.Contracts ?? subscription.Members.Select(m => WorkflowEventContract.Create(
                EventName.Create(m.EventName), new EventContractVersion(m.Version))).ToArray();
            return new global::OrcaCore.ActiveWaitSnapshot(wait.WaitId,
                FailureProvenance.LocationFromCompilerPath(obligation.AuthoredPath), null,
                subscription.Correlation is null ? null : CorrelationId.Create(subscription.Correlation),
                wait.RegisteredAt, deadline, EventName.Create(subscription.Name), Array.AsReadOnly(members.ToArray()));
        }
        return new global::OrcaCore.ActiveWaitSnapshot(
            wait.WaitId,
            FailureProvenance.LocationFromCompilerPath(obligation.AuthoredPath),
            WorkflowEventContract.Create(
                EventName.Create(wait.EventName),
                new EventContractVersion(checkpointWait?.EventContractVersion ?? wait.EventContractVersion)),
            wait.CorrelationId,
            wait.RegisteredAt,
            deadline, null, []);
    }

    private async ValueTask<WorkflowFailure?> ReadFailureAsync(
        ProjectionSnapshot snapshot, CancellationToken cancellationToken)
    {
        // Parked continuations expose retry diagnostics only on the operational projection.
        if (!IsTerminal(snapshot.Status))
            return null;

        // The summary is for display. Only the matching terminal checkpoint can
        // identify a failed item, preserve code punctuation and carry ordered causes.
        if (snapshot.Status == WorkflowInstanceStatus.Failed && snapshot.StreamVersion is { } version)
        {
            var checkpoint = await eventStore.LoadCheckpointAsync(snapshot.InstanceId, cancellationToken)
                .ConfigureAwait(false);
            if (checkpoint.HasValue && checkpoint.Value.StreamVersion.Value == version &&
                checkpoint.Value.Status == WorkflowInstanceStatus.Failed &&
                checkpoint.Value.ContentType == DurableExecutionEnvelopeV2.ContentType)
            {
                var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload);
                if (!envelope.InstanceId.Equals(snapshot.InstanceId))
                    throw new InvalidDataException("Terminal checkpoint belongs to another instance.");
                var root = envelope.Fibers.Single(fiber => fiber.FiberId == envelope.RootFiberId);
                if (root is { Phase: DurableFiberPhase.Failed, Failure: { } failure })
                {
                    // New unhandled root failures retain the legacy checkpoint slice.
                    // Only a matching committed summary may supply their public code.
                    const string unhandled = "WF-STEP-UNHANDLED: ";
                    if (failure is { Code: "WF-LEGACY-LIFECYCLE", OccurrenceKind: "root", Causes.Count: 0 } &&
                        snapshot.ErrorSummary is { } summary && summary.StartsWith(unhandled, StringComparison.Ordinal) &&
                        failure.Message.EndsWith(": " + summary[unhandled.Length..], StringComparison.Ordinal))
                        failure = failure with { Code = "WF-STEP-UNHANDLED", Message = summary[unhandled.Length..] };
                    return Core.Authoring.AuthoringContracts.Failure(Driver.DurableFiberEnvelopeMapper.FromEnvelopeFailure(failure));
                }
            }
        }

        // Older records and failures before the first checkpoint only have a summary.
        if (string.IsNullOrWhiteSpace(snapshot.ErrorSummary))
        {
            return null;
        }

        var separator = snapshot.ErrorSummary.IndexOf(':', StringComparison.Ordinal);
        var code = separator > 0 ? snapshot.ErrorSummary[..separator] : "WF-RUNTIME-FAILED";
        var message = separator > 0
            ? snapshot.ErrorSummary[(separator + 1)..].Trim()
            : snapshot.ErrorSummary;
        return global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.WorkflowFailure(
            code,
            message,
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.AuthoredLocation("workflow:$"),
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RootFailureOccurrence(),
            []);
    }

    private static bool IsTerminal(WorkflowInstanceStatus status) =>
        status is WorkflowInstanceStatus.Completed or
            WorkflowInstanceStatus.Failed or
            WorkflowInstanceStatus.TimedOut or
            WorkflowInstanceStatus.Cancelled or
            WorkflowInstanceStatus.Terminated;

    private sealed record DefinitionKey(DefinitionId Id, DefinitionVersion Version);
    private sealed record Registration(
        object Handle,
        WorkflowContractManifest Manifest,
        DefinitionFingerprint Fingerprint,
        Type StateType)
    {
        // Persisted fingerprints describe schemas. A local binding must also preserve their roles.
        internal THandle? Resolve<THandle>(DefinitionFingerprint fingerprint, Type stateType)
            where THandle : class =>
            StateType == stateType && Fingerprint.Equals(fingerprint) ? Handle as THandle : null;
    }

    private sealed record StartCoreResult(
        InstanceBinding? Binding,
        bool WasExisting,
        StartIdempotencyConflict? Conflict);
    private sealed record InstanceBinding(
        InstanceId InstanceId,
        DefinitionId DefinitionId,
        DefinitionVersion DefinitionVersion,
        DefinitionFingerprint DefinitionFingerprint,
        Type StateType)
    {
        private readonly object startGate = new();
        private DateTimeOffset? startedAt;
        internal DateTimeOffset? ReadStartedAt() { lock (startGate) return startedAt; }
        internal DateTimeOffset RememberStartedAt(DateTimeOffset value)
        {
            lock (startGate) return startedAt ??= value;
        }
    }
    private sealed record StartBinding(
        InstanceId InstanceId,
        DefinitionId DefinitionId,
        DefinitionVersion DefinitionVersion,
        DefinitionFingerprint DefinitionFingerprint,
        PayloadFingerprint InputFingerprint,
        string InputSchemaDigest);
}
