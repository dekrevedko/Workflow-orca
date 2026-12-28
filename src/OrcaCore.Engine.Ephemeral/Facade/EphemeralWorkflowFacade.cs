using OrcaCore.Core.Compilation;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using OrcaCore.Core.Definitions;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Core.Internal;
using OrcaCore.Internal;
using LegacySnapshot = OrcaCore.Engine.Ephemeral.Execution.EphemeralWorkflowInstanceSnapshot;
using LegacyStatus = OrcaCore.WorkflowInstanceStatus;

namespace OrcaCore.Engine.Ephemeral;

internal sealed partial class EphemeralWorkflowDefinitionRegistry : IWorkflowDefinitionRegistry, IDisposable
{
    private readonly object gate;
    // Same-key starts wait for the in-flight owner of that key; unrelated
    // starts never queue behind another workflow's run to first suspension.
    private readonly Dictionary<string, TaskCompletionSource> pendingStarts = new(StringComparer.Ordinal);
    private readonly Dictionary<DefinitionKey, Registration> registrations = [];
    private readonly Dictionary<string, StartBinding> starts = new(StringComparer.Ordinal);
    private readonly Dictionary<InstanceId, InstanceBinding> instances = [];
    private readonly EphemeralWorkflowEngine engine;

    public EphemeralWorkflowDefinitionRegistry(EphemeralWorkflowEngine engine)
    {
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
        gate = engine.VisibilityGate;
    }

    public WorkflowRegistrationResult<EphemeralDefinitionHandle<TInput>> Register<TInput>(
        EphemeralWorkflowDefinition<TInput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return RegisterCore(
            definition.DefinitionId, definition.DefinitionVersion, definition.DefinitionFingerprint,
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RuntimeDefinition(definition),
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RuntimeStateType(definition),
            () => global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.EphemeralDefinitionHandle<TInput>(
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

    public WorkflowRegistrationResult<EphemeralDefinitionHandle<TInput, TOutput>> Register<TInput, TOutput>(
        EphemeralWorkflowDefinition<TInput, TOutput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return RegisterCore(
            definition.DefinitionId, definition.DefinitionVersion, definition.DefinitionFingerprint,
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RuntimeDefinition(definition),
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RuntimeStateType(definition),
            () => global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.EphemeralDefinitionHandle<TInput, TOutput>(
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

    public WorkflowRegistrationResult<DurableDefinitionHandle<TInput>> Register<TInput>(
        DurableWorkflowDefinition<TInput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new WorkflowRegistrationResult<DurableDefinitionHandle<TInput>>.HostIncompatible(
            new DefinitionHostCompatibilityFailure.EngineModeMismatch(
                WorkflowMode.Ephemeral,
                WorkflowMode.Durable));
    }

    public WorkflowRegistrationResult<DurableDefinitionHandle<TInput, TOutput>> Register<TInput, TOutput>(
        DurableWorkflowDefinition<TInput, TOutput> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return new WorkflowRegistrationResult<DurableDefinitionHandle<TInput, TOutput>>.HostIncompatible(
            new DefinitionHostCompatibilityFailure.EngineModeMismatch(
                WorkflowMode.Ephemeral,
                WorkflowMode.Durable));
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

    internal IReadOnlyList<InstanceBinding> ListInstances() =>
        GetInstancesSnapshot();

    internal bool TryGetInstance(InstanceId instanceId, out InstanceBinding? binding)
    {
        lock (gate)
        {
            return instances.TryGetValue(instanceId, out binding);
        }
    }

    private WorkflowRegistrationResult<THandle> RegisterCore<THandle>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint fingerprint,
        object runtimeDefinition,
        Type stateType,
        Func<THandle> createHandle)
        where THandle : class
    {
        var typedRuntime = EphemeralDefinitionRuntime.Bind(engine, runtimeDefinition);
        var key = new DefinitionKey(definitionId, definitionVersion);
        var missingPools = typedRuntime.MissingTransientPools();
        if (missingPools.Count > 0)
        {
            return new WorkflowRegistrationResult<THandle>.HostIncompatible(
                new DefinitionHostCompatibilityFailure.MissingTransientPools(missingPools));
        }

        if (engine.ResourceFailure(runtimeDefinition) is { } resourceFailure)
            return new WorkflowRegistrationResult<THandle>.HostIncompatible(resourceFailure);

        lock (gate)
        {
            using var registrationOwnership = engine.HostLifetime.AdmitStart();
            if (registrations.TryGetValue(key, out var existing))
            {
                if (WorkflowContractSet.Same(existing.Manifest, WorkflowContractSet.Manifest(runtimeDefinition)) &&
                    existing.Resolve<THandle>(fingerprint, stateType) is { } registered)
                    return new WorkflowRegistrationResult<THandle>.Registered(registered);
                WorkflowContractSet.ReportMismatch(existing.Manifest, runtimeDefinition);
                return new WorkflowRegistrationResult<THandle>.Conflict(
                        FacadeValueFactory.RegistrationConflict(
                            definitionId,
                            definitionVersion,
                            existing.Fingerprint,
                            fingerprint));
            }

            if (engine.Contracts.Bind([WorkflowContractCandidate.Create(
                definitionId.Value, definitionVersion.Value, fingerprint.Value, runtimeDefinition)]) is { } mismatch)
            {
                System.Diagnostics.Trace.TraceWarning(mismatch.Diagnostic);
                return new WorkflowRegistrationResult<THandle>.Conflict(
                    FacadeValueFactory.RegistrationConflict(definitionId, definitionVersion,
                        new DefinitionFingerprint(mismatch.Fingerprint), fingerprint));
            }
            typedRuntime.Register();

            var handle = createHandle();
            registrations.Add(
                key,
                new Registration(handle!, WorkflowContractSet.Manifest(runtimeDefinition), fingerprint, stateType, runtimeDefinition, typedRuntime));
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
        lock (gate)
        {
            if (registrations.TryGetValue(
                    new DefinitionKey(definitionId, definitionVersion),
                    out var registration) &&
                WorkflowContractSet.Same(registration.Manifest, proof) &&
                registration.Resolve<THandle>(definitionFingerprint, stateType) is { } handle)
            {
                return handle;
            }
        }

        throw global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.DefinitionNotRegistered(
            definitionId,
            definitionVersion,
            definitionFingerprint);
    }

    private static WorkflowDefinitionRegistrationConflictException StagedRegistrationConflict(
        IEphemeralStagedWorkflowDefinition definition,
        DefinitionFingerprint existingFingerprint)
    {
        var conflict = FacadeValueFactory.RegistrationConflict(
            definition.DefinitionId,
            definition.DefinitionVersion,
            existingFingerprint,
            definition.DefinitionFingerprint);
        return global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RegistrationConflict(
            conflict);
    }

    private async ValueTask<WorkflowStartResult<WorkflowInstanceHandle>> StartAsync<TInput>(
        EphemeralWorkflowDefinition<TInput> definition,
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken)
    {
        var started = await StartCoreAsync(
            definition.DefinitionId,
            definition.DefinitionVersion,
            definition.DefinitionFingerprint,
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RuntimeStateType(definition),
            input,
            idempotencyKey,
            cancellationToken).ConfigureAwait(false);
        return started.Conflict is not null
            ? new WorkflowStartResult<WorkflowInstanceHandle>.Conflict(started.Conflict)
            : new WorkflowStartResult<WorkflowInstanceHandle>.Accepted(
                CreateInstanceHandle(started.Instance!),
                started.WasExisting);
    }

    private async ValueTask<WorkflowStartResult<WorkflowInstanceHandle<TOutput>>> StartAsync<TInput, TOutput>(
        EphemeralWorkflowDefinition<TInput, TOutput> definition,
        TInput input,
        StartIdempotencyKey idempotencyKey,
        CancellationToken cancellationToken)
    {
        var started = await StartCoreAsync(
            definition.DefinitionId,
            definition.DefinitionVersion,
            definition.DefinitionFingerprint,
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RuntimeStateType(definition),
            input,
            idempotencyKey,
            cancellationToken).ConfigureAwait(false);
        return started.Conflict is not null
            ? new WorkflowStartResult<WorkflowInstanceHandle<TOutput>>.Conflict(started.Conflict)
            : new WorkflowStartResult<WorkflowInstanceHandle<TOutput>>.Accepted(
                CreateInstanceHandle<TOutput>(started.Instance!),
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
        cancellationToken.ThrowIfCancellationRequested();
        using var startOwnership = engine.HostLifetime.AdmitStart();
        var inputBytes = CoreWorkflowValueCodec.Serialize(input, typeof(TInput), out var detached);
        var inputFingerprint = FacadeValueFactory.PayloadFingerprint(inputBytes);
        var inputSchemaDigest = WorkflowWireSchema.Digest(typeof(TInput));

        TaskCompletionSource? reservation = null;
        LegacySnapshot? provisional = null;
        try
        {
            while (reservation is null)
            {
                StartCoreResult? replay = null;
                EphemeralInstanceLifetime.WorkLease? replayPin = null;
                Task? inFlight = null;
                lock (gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    engine.HostLifetime.RequireOpen();
                    if (starts.TryGetValue(idempotencyKey.Value, out var existing))
                    {
                        if (!engine.TryGetFacadeInstance(existing.InstanceId, out var retained) ||
                            !retained!.Lifetime.TryPin(out replayPin))
                        {
                            starts.Remove(idempotencyKey.Value);
                            if (instances.Remove(existing.InstanceId, out var stale)) stale.Access.Release(retired: true);
                        }
                        else if (existing.DefinitionId.Equals(definitionId) &&
                            existing.DefinitionVersion.Equals(definitionVersion) &&
                            existing.DefinitionFingerprint.Equals(definitionFingerprint) &&
                            existing.InputSchemaDigest == inputSchemaDigest &&
                            existing.InputFingerprint.Equals(inputFingerprint))
                            replay = new StartCoreResult(instances[existing.InstanceId], true, null);
                        else
                            replay = new StartCoreResult(null, false, FacadeValueFactory.StartConflict(
                                idempotencyKey, existing, definitionId, definitionVersion, definitionFingerprint, inputFingerprint));
                    }
                    if (replay is null)
                    {
                        if (pendingStarts.TryGetValue(idempotencyKey.Value, out var owner)) inFlight = owner.Task;
                        else
                        {
                            reservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            pendingStarts.Add(idempotencyKey.Value, reservation);
                        }
                    }
                }
                if (replay is not null)
                {
                    using (replayPin) return replay;
                }
                if (inFlight is not null) await inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            IEphemeralDefinitionRuntime typedRuntime;
            lock (gate) typedRuntime = registrations[new DefinitionKey(definitionId, definitionVersion)].Runtime;
            var snapshot = await typedRuntime.StartAsync(definitionId, definitionVersion, (TInput)detached!, cancellationToken).ConfigureAwait(false);
            provisional = snapshot;
            if (!engine.TryGetFacadeInstance(snapshot.InstanceId, out var runtime))
                throw FacadeValueFactory.InstanceNotFound(snapshot.InstanceId);
            using var publicationOwnership = runtime!.Lifetime.Own();
            var publishedId = snapshot.InstanceId;
            runtime.Lifetime.RegisterCleanup(this, () => ForgetPublishedInstance(publishedId));

            var instance = new InstanceBinding(
                snapshot.InstanceId,
                definitionId,
                definitionVersion,
                definitionFingerprint,
                stateType, typedRuntime, runtime.Lifetime.FinalSettlement, new InstanceHandleAccess(this));

            lock (gate)
            {
                if (!engine.TryAcceptStart(snapshot.InstanceId, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (engine.HostLifetime.IsStopping) throw new global::OrcaCore.Hosting.EphemeralHostStoppingException();
                    throw FacadeValueFactory.InstanceNotFound(snapshot.InstanceId);
                }
                instances.Add(snapshot.InstanceId, instance);
                starts.Add(
                    idempotencyKey.Value,
                    new StartBinding(
                        snapshot.InstanceId,
                        definitionId,
                        definitionVersion,
                        definitionFingerprint,
                        inputFingerprint,
                        inputSchemaDigest));
            }

            return new StartCoreResult(instance, false, null);
        }
        catch (Exception original)
        {
            if (provisional is not null)
            {
                try { await engine.AbortProvisionalStartAsync(provisional.InstanceId).ConfigureAwait(false); }
                catch (Exception cleanupError) { original.Data["OrcaCore.AbortCleanupError"] = cleanupError; }
            }
            throw;
        }
        finally
        {
            if (reservation is not null)
            {
                lock (gate) pendingStarts.Remove(idempotencyKey.Value);
                reservation.TrySetResult();
            }
        }
    }

    private void ForgetPublishedInstance(InstanceId instanceId)
    {
        lock (gate)
        {
            if (instances.Remove(instanceId, out var retired)) retired.Access.Release(retired: true);
            foreach (var key in starts.Where(pair => pair.Value.InstanceId.Equals(instanceId))
                         .Select(pair => pair.Key).ToArray()) starts.Remove(key);
        }
    }

    private WorkflowInstanceHandle CreateInstanceHandle(InstanceBinding binding)
    {
        var address = binding with { Runtime = null };
        return FacadeHandleFactory.Create(
            address.InstanceId,
            token => address.Access.Require(address.InstanceId, token).GetSnapshotAsync(address, token),
            (requestedType, token) => address.Access.Require(address.InstanceId, token).GetStateAsync(address, requestedType, token),
            token => address.Access.Require(address.InstanceId, token).RequestCancellationAsync(address, token),
            token => address.Access.Require(address.InstanceId, token).TerminateAsync(address, token), address.Settlement);
    }

    private WorkflowInstanceHandle<TOutput> CreateInstanceHandle<TOutput>(InstanceBinding binding)
    {
        var address = binding with { Runtime = null };
        return FacadeHandleFactory.Create<TOutput>(
            address.InstanceId,
            token => address.Access.Require(address.InstanceId, token).GetSnapshotAsync(address, token),
            (requestedType, token) => address.Access.Require(address.InstanceId, token).GetStateAsync(address, requestedType, token),
            token => address.Access.Require(address.InstanceId, token).RequestCancellationAsync(address, token),
            token => address.Access.Require(address.InstanceId, token).TerminateAsync(address, token),
            token => address.Access.Require(address.InstanceId, token).GetOutputAsync<TOutput>(address, token),
            token => address.Access.Require(address.InstanceId, token).WaitForOutputAsync<TOutput>(address, token), address.Settlement);
    }

    public void Dispose()
    {
        lock (gate)
            foreach (var binding in instances.Values) binding.Access.Release(retired: false);
    }

    // Keep ordinary authority live until definitive retirement or owner disposal.
    // An issued receipt must not prolong the registry/DI graph after that boundary.
    internal sealed class InstanceHandleAccess(EphemeralWorkflowDefinitionRegistry owner)
    {
        private EphemeralWorkflowDefinitionRegistry? registry = owner;
        private int releasedState;

        internal EphemeralWorkflowDefinitionRegistry Require(InstanceId id, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref registry) is { } current) return current;
            if (Volatile.Read(ref releasedState) == 1) throw FacadeValueFactory.InstanceNotFound(id);
            throw new ObjectDisposedException(nameof(EphemeralWorkflowDefinitionRegistry));
        }

        internal void Release(bool retired)
        {
            Volatile.Write(ref releasedState, retired ? 1 : 2);
            Volatile.Write(ref registry, null);
        }
    }

    private global::OrcaCore.WorkflowInstanceSnapshot MapSnapshot(
        InstanceBinding binding,
        LegacySnapshot snapshot,
        bool cancellationRequested)
    {
        var terminal = IsTerminal(snapshot.Status);
        return new global::OrcaCore.WorkflowInstanceSnapshot(
            snapshot.InstanceId,
            WorkflowMode.Ephemeral,
            snapshot.DefinitionId,
            snapshot.DefinitionVersion,
            binding.DefinitionFingerprint,
            cancellationRequested && !terminal
                ? WorkflowInstanceStatus.CancellationRequested
                : MapStatus(snapshot.Status),
            snapshot.CreatedAt,
            terminal ? snapshot.UpdatedAt : null,
            string.IsNullOrWhiteSpace(snapshot.EndOutcomeName)
                ? null
                : WorkflowOutcomeName.Create(snapshot.EndOutcomeName),
            MapFailure(snapshot),
            snapshot.ActiveWaits.Select(MapWait).ToArray());
    }

    private static global::OrcaCore.ActiveWaitSnapshot MapWait(
        OrcaCore.Engine.Ephemeral.Execution.EphemeralActiveWaitSnapshot wait) =>
        new(
            wait.WaitId,
            FailureProvenance.LocationFromCompilerPath(wait.AuthoredPath),
            wait.SubscriptionName is null ? wait.EventContract : null,
            wait.CorrelationId,
            wait.RegisteredAt,
            wait.Deadline,
            wait.SubscriptionName,
            wait.SubscriptionContracts);

    private static WorkflowFailure? MapFailure(LegacySnapshot snapshot)
    {
        if (snapshot.StructuredFailure is { } failure) return failure;
        if (string.IsNullOrWhiteSpace(snapshot.ErrorSummary))
        {
            return null;
        }

        var separator = snapshot.ErrorSummary.IndexOf(':', StringComparison.Ordinal);
        var code = separator > 0 ? snapshot.ErrorSummary[..separator] : "WF-RUNTIME-FAILED";
        var message = separator > 0
            ? snapshot.ErrorSummary[(separator + 1)..].Trim()
            : snapshot.ErrorSummary;
        return global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.WorkflowFailure(
            code,
            message,
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.AuthoredLocation("workflow:$"),
            global::OrcaCore.Engine.Ephemeral.Internal.EphemeralContractAdapter.RootFailureOccurrence(),
            []);
    }

    private static WorkflowInstanceStatus MapStatus(LegacyStatus status) => status switch
    {
        LegacyStatus.Running => WorkflowInstanceStatus.Running,
        LegacyStatus.Waiting => WorkflowInstanceStatus.Waiting,
        LegacyStatus.Completed => WorkflowInstanceStatus.Completed,
        LegacyStatus.Failed => WorkflowInstanceStatus.Failed,
        LegacyStatus.TimedOut => WorkflowInstanceStatus.TimedOut,
        LegacyStatus.Cancelled => WorkflowInstanceStatus.Cancelled,
        LegacyStatus.Terminated => WorkflowInstanceStatus.Terminated,
        _ => WorkflowInstanceStatus.Pending
    };

    private static bool IsTerminal(LegacyStatus status) =>
        status is LegacyStatus.Completed or
            LegacyStatus.Failed or
            LegacyStatus.TimedOut or
            LegacyStatus.Cancelled or
            LegacyStatus.Terminated;

    private IReadOnlyList<InstanceBinding> GetInstancesSnapshot()
    {
        lock (gate)
        {
            return instances.Values.ToArray();
        }
    }

    private sealed record DefinitionKey(DefinitionId Id, DefinitionVersion Version);
    private sealed record Registration(
        object Handle,
        WorkflowContractManifest Manifest,
        DefinitionFingerprint Fingerprint,
        Type StateType,
        object RuntimeDefinition,
        IEphemeralDefinitionRuntime Runtime)
    {
        // Persisted fingerprints describe schemas. A local binding must also preserve their roles.
        internal THandle? Resolve<THandle>(DefinitionFingerprint fingerprint, Type stateType)
            where THandle : class =>
            StateType == stateType && Fingerprint.Equals(fingerprint) ? Handle as THandle : null;
    }

    private sealed record StartCoreResult(
        InstanceBinding? Instance,
        bool WasExisting,
        StartIdempotencyConflict? Conflict);

    internal sealed record InstanceBinding(
        InstanceId InstanceId,
        DefinitionId DefinitionId,
        DefinitionVersion DefinitionVersion,
        DefinitionFingerprint DefinitionFingerprint,
        Type StateType,
        IEphemeralDefinitionRuntime? Runtime,
        Task Settlement,
        InstanceHandleAccess Access);

    internal sealed record StartBinding(
        InstanceId InstanceId,
        DefinitionId DefinitionId,
        DefinitionVersion DefinitionVersion,
        DefinitionFingerprint DefinitionFingerprint,
        PayloadFingerprint InputFingerprint,
        string InputSchemaDigest);
}

internal enum EphemeralEventRouteStatus
{
    Accepted,
    Duplicate,
    NoActiveWait,
    InstanceTerminal,
    EventConflict,
    FanoutLimitExceeded
}

internal sealed record EphemeralEventRouteResult(
    EphemeralEventRouteStatus Status,
    InstanceId? InstanceId);

file static class FacadeHandleFactory
{
    internal static WorkflowInstanceHandle Create(
        InstanceId instanceId,
        Func<CancellationToken, ValueTask<global::OrcaCore.WorkflowInstanceSnapshot>> getSnapshot,
        Func<Type, CancellationToken, ValueTask<object?>> getState,
        Func<CancellationToken, ValueTask<WorkflowCancellationRequestStatus>> requestCancellation,
        Func<CancellationToken, ValueTask<WorkflowTerminationStatus>> terminate,
        Task settlement) =>
        new(instanceId, getSnapshot, getState, requestCancellation, terminate, settlement);

    internal static WorkflowInstanceHandle<TOutput> Create<TOutput>(
        InstanceId instanceId,
        Func<CancellationToken, ValueTask<global::OrcaCore.WorkflowInstanceSnapshot>> getSnapshot,
        Func<Type, CancellationToken, ValueTask<object?>> getState,
        Func<CancellationToken, ValueTask<WorkflowCancellationRequestStatus>> requestCancellation,
        Func<CancellationToken, ValueTask<WorkflowTerminationStatus>> terminate,
        Func<CancellationToken, ValueTask<WorkflowOutputResult<TOutput>>> getOutput,
        Func<CancellationToken, ValueTask<TOutput>> waitForOutput,
        Task settlement) =>
        new(instanceId, getSnapshot, getState, requestCancellation, terminate, getOutput, waitForOutput, settlement);
}

internal static class FacadeValueFactory
{
    internal static PayloadFingerprint PayloadFingerprint(ReadOnlySpan<byte> bytes) =>
        new(Convert.ToHexString(SHA256.HashData(bytes)));

    internal static DefinitionRegistrationConflict RegistrationConflict(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint existing,
        DefinitionFingerprint attempted) =>
        new DefinitionRegistrationConflict(
            definitionId,
            definitionVersion,
            existing,
            attempted);

    internal static StartIdempotencyConflict StartConflict(
        StartIdempotencyKey key,
        EphemeralWorkflowDefinitionRegistry.StartBinding existing,
        DefinitionId attemptedId,
        DefinitionVersion attemptedVersion,
        DefinitionFingerprint attemptedFingerprint,
        PayloadFingerprint attemptedInput) =>
        new StartIdempotencyConflict(
            key,
            existing.DefinitionId,
            existing.DefinitionVersion,
            existing.DefinitionFingerprint,
            existing.InputFingerprint,
            attemptedId,
            attemptedVersion,
            attemptedFingerprint,
            attemptedInput);

    internal static WorkflowInstanceNotFoundException InstanceNotFound(InstanceId instanceId) =>
        new WorkflowInstanceNotFoundException(instanceId);

    internal static WorkflowInstanceDefinitionMismatchException InstanceDefinitionMismatch(
        InstanceId instanceId,
        DefinitionId expected,
        DefinitionId actual) =>
        new WorkflowInstanceDefinitionMismatchException(instanceId, expected, actual);

    internal static WorkflowStateTypeMismatchException StateTypeMismatch(
        InstanceId instanceId,
        Type actual,
        Type requested) =>
        new WorkflowStateTypeMismatchException(instanceId, actual, requested);

    internal static WorkflowOutputUnavailableException OutputUnavailable(
        WorkflowInstanceStatus status,
        WorkflowFailure? failure,
        Exception? original = null) =>
        new WorkflowOutputUnavailableException(status, failure, original);

    internal static AmbiguousWaitRegistrationException AmbiguousWait(
        DefinitionId definitionId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId) =>
        new AmbiguousWaitRegistrationException(definitionId, eventContract, correlationId);

}
