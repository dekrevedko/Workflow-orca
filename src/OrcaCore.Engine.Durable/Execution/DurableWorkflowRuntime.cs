using System.Reflection;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using OrcaCore.Internal;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Internal;

namespace OrcaCore.Engine.Durable.Execution;

/// <summary>
/// Public durable workflow facade: definition registration, version-bound starts, and event
/// delivery. Registered definitions are driven by the durable driver — no caller ever issues
/// kernel commands by hand (DR-032/DR-061).
/// </summary>
internal sealed class DurableWorkflowRuntime
{
    private static readonly MethodInfo RegisterRuntimeDefinitionMethod = typeof(DurableWorkflowRuntime)
        .GetMethods(BindingFlags.Instance | BindingFlags.Public)
        .Single(method =>
            method.Name == nameof(RegisterDefinition) &&
            method.IsGenericMethodDefinition &&
            method.GetParameters() is [{ ParameterType.IsGenericType: true } parameter] &&
            parameter.ParameterType.GetGenericTypeDefinition() == typeof(WorkflowDefinition<>));

    private readonly DurableCommandProcessor commandProcessor;
    private readonly DurableDefinitionRegistry definitions;
    private readonly TimeProvider timeProvider;
    private readonly JsonWorkflowPayloadSerializer payloadSerializer;
    private readonly DurableStartService startService;
    private readonly IWorkflowProjectionStore? projectionStore;
    private readonly DurableDriverCatalog driverCatalog;
    private readonly DurableWorkflowDriver driver;

    /// <summary>
    /// Initializes the durable workflow facade.
    /// </summary>
    public DurableWorkflowRuntime(
        DurableCommandProcessor commandProcessor,
        DurableDefinitionRegistry definitions,
        TimeProvider timeProvider,
        DurableDriverBudget? driverBudget = null,
        IWorkflowProjectionStore? projectionStore = null,
        IDurableDriverObserver? driverObserver = null)
    {
        ArgumentNullException.ThrowIfNull(commandProcessor);
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(timeProvider);

        this.commandProcessor = commandProcessor;
        this.definitions = definitions;
        this.timeProvider = timeProvider;
        payloadSerializer = new JsonWorkflowPayloadSerializer();
        this.projectionStore =
            projectionStore ??
            commandProcessor.EventStore as IWorkflowProjectionStore;
        driverCatalog = new DurableDriverCatalog(definitions);
        startService = new DurableStartService(commandProcessor);
        driver = new DurableWorkflowDriver(
            commandProcessor,
            driverCatalog,
            payloadSerializer,
            timeProvider,
            driverBudget,
            driverObserver,
            this.projectionStore is null ? null : new DurableResourceLeaseRecovery(
                commandProcessor, this.projectionStore, timeProvider));
    }

    internal DurableDefinitionRegistry Definitions => definitions;
    internal DurableContractBindings? Contracts => definitions.Contracts;
    internal WorkerCapabilities? Capabilities => definitions.Capabilities;
    internal CompiledWorkflowPlan? ResolvePlan(DefinitionId id, DefinitionVersion version) =>
        definitions.ResolvePlan(id, version);

    internal void EnsureCatalogInstalled() => definitions.EnsureInstalled();

    internal DateTimeOffset UtcNow => timeProvider.GetUtcNow();

    /// <summary>
    /// Registers one durable workflow definition version. Definition shapes the durable driver
    /// cannot execute fail fast here with a capability diagnostic (DR-010).
    /// </summary>
    public void RegisterDefinition<TState>(WorkflowDefinition<TState> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        driverCatalog.Register(definition);
    }

    internal void RegisterDefinition(object applicationDefinition)
    {
        ArgumentNullException.ThrowIfNull(applicationDefinition);
        var runtimeDefinition =
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeDefinition(
                applicationDefinition);
        var stateType =
            global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeStateType(
                applicationDefinition);
        RegisterRuntimeDefinitionMethod
            .MakeGenericMethod(stateType)
            .Invoke(this, [runtimeDefinition]);
    }

    /// <summary>
    /// Starts a registered workflow definition or returns the instance previously started with
    /// the same key, then drives the instance to its next suspension point.
    /// </summary>
    public async Task<DurableWorkflowStartResult> StartOrGetAsync<TInput, TState>(
        string idempotencyKey,
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        TInput input,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentNullException.ThrowIfNull(definitionId);
        ArgumentNullException.ThrowIfNull(definitionVersion);
        var definition = definitions.Resolve<TState>(definitionId, definitionVersion);
        var plan = (CompiledWorkflowPlan)WorkflowDefinitionRuntime.GetPlan(definition);
        var captured = DurableStartInput.Capture(input);
        if (definitions.ResolveBinding(definitionId, definitionVersion)?.InputType is { } expected &&
            captured.Payload.SchemaDigest != WorkflowWireSchema.Digest(expected))
            throw new WorkflowVersionException("The start input schema does not match the registered initializer.");
        var result = await StartOrGetSerializedCoreAsync(
                idempotencyKey,
                definitionId,
                definitionVersion,
                plan.Fingerprint,
                captured.Fingerprint.Value,
                captured.Payload,
                cancellationToken)
            .ConfigureAwait(false);
        if (result.ConflictingBinding is { } conflict)
        {
            throw new WorkflowVersionException(
                $"Start idempotency key '{idempotencyKey}' is already bound to definition " +
                $"'{conflict.DefinitionId}' version '{conflict.DefinitionVersion}' with different " +
                "definition or fixed-codec input bytes.");
        }

        if (result.ConflictingPendingIntent is { } pendingConflict)
        {
            throw new WorkflowVersionException(
                $"Start idempotency key '{idempotencyKey}' is reserved by pending definition " +
                $"'{pendingConflict.DefinitionId}' version '{pendingConflict.DefinitionVersion}' with different " +
                "definition or fixed-codec input bytes.");
        }

        return new DurableWorkflowStartResult(
            RequireStartedInstance(result),
            definitionId,
            definitionVersion,
            result.Created);
    }

    internal async Task<DurableFacadeStartResult> StartOrGetForFacadeAsync<TState>(
        string idempotencyKey,
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint,
        DurableStartInput input,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentNullException.ThrowIfNull(definitionId);
        ArgumentNullException.ThrowIfNull(definitionVersion);
        ArgumentNullException.ThrowIfNull(definitionFingerprint);
        definitions.Resolve<TState>(definitionId, definitionVersion);

        var result = await StartOrGetSerializedCoreAsync(
                idempotencyKey,
                definitionId,
                definitionVersion,
                definitionFingerprint.Value,
                input.Fingerprint.Value,
                input.Payload,
                cancellationToken)
            .ConfigureAwait(false);
        return new DurableFacadeStartResult(
            result.InstanceId,
            result.Created,
            result.ConflictingBinding,
            result.ConflictingPendingIntent);
    }

    private async Task<StartOrGetResult> StartOrGetSerializedCoreAsync(
        string idempotencyKey,
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        string definitionFingerprint,
        string inputFingerprint,
        SerializedPayload? serializedInput,
        CancellationToken cancellationToken,
        CancellationToken admissionToken = default)
    {
        var result = await startService
            .StartOrGetAsync(
                new StartOrGetRequest(
                    idempotencyKey,
                    definitionId,
                    definitionVersion,
                    definitionFingerprint,
                    inputFingerprint,
                    serializedInput,
                    timeProvider.GetUtcNow()),
                cancellationToken,
                admissionToken)
            .ConfigureAwait(false);
        // The committed start already has a durable continuation. A stopping
        // inbox worker must leave it to a successor instead of entering a drive.
        if (result.ConflictingBinding is not null || result.ConflictingPendingIntent is not null ||
            admissionToken.IsCancellationRequested)
        {
            return result;
        }

        var instanceId = RequireStartedInstance(result);

        if (projectionStore is not null)
        {
            _ = await new DurableResourceLeaseRecovery(
                    commandProcessor,
                    projectionStore,
                    timeProvider)
                .ReconcileReleaseGapsAsync(instanceId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (admissionToken.IsCancellationRequested) return result;
        var segment = await driver.DriveVisitAsync(instanceId, DurableDriveMode.Opportunistic,
            failureCursor: null, admissionToken, cancellationToken).ConfigureAwait(false);
        if (result.Created && segment.StartRejection is { } rejection) throw rejection;
        return result;
    }

    internal async Task<PendingStartMaterializationResult> TryMaterializePendingStartAsync(
        DurableEventEnvelope envelope,
        CancellationToken cancellationToken,
        CancellationToken admissionToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var route = envelope.Route;
        if (!string.Equals(route.Kind, InboxRouteKinds.StartOrDeliver, StringComparison.Ordinal) ||
            route.DefinitionId is not { } definitionId ||
            route.DefinitionVersion is not { } definitionVersion ||
            string.IsNullOrWhiteSpace(route.StartIdempotencyKey) ||
            string.IsNullOrWhiteSpace(route.WorkflowInputContentType) ||
            route.WorkflowInputPayload is null)
        {
            return PendingStartMaterializationResult.Unresolvable(
                DurableInboxPoisonCodes.StartIntentInvalid,
                "The accepted start intent is missing its exact definition or fixed-codec input binding.");
        }

        var binding = definitions.ResolveBinding(definitionId, definitionVersion);
        // A host that owns another version cannot pronounce this accepted intent invalid.
        // Inline delivery, autonomous discovery and retries all cross this same boundary.
        if (binding is null || Capabilities is { } local &&
            (binding.ContractDigest is not { } digest ||
             !local.Executions.Contains(WorkerCapabilities.ExecutionKey(
                 definitionId.Value, definitionVersion.Value, binding.Fingerprint, digest, binding.ProtectedPolicyDigest)) ||
             commandProcessor.EventStore is IWorkflowContractCatalog catalog && local.Incarnation != catalog.Incarnation))
            return PendingStartMaterializationResult.NotOwned;

        if (binding.InputType is null ||
            route.WorkflowInputSchemaDigest != WorkflowWireSchema.Digest(binding.InputType))
        {
            return PendingStartMaterializationResult.Unresolvable(
                DurableInboxPoisonCodes.StartBindingIncompatible,
                "The accepted start input schema does not match the exact definition.");
        }

        var inputFingerprint = DurableWorkflowInputFingerprint.Create(route.WorkflowInputPayload);
        var result = await StartOrGetSerializedCoreAsync(
            route.StartIdempotencyKey,
            definitionId,
            definitionVersion,
            binding.Fingerprint,
            inputFingerprint,
            new SerializedPayload(route.WorkflowInputContentType, [.. route.WorkflowInputPayload])
            {
                SchemaDigest = route.WorkflowInputSchemaDigest
            },
            cancellationToken,
            admissionToken).ConfigureAwait(false);
        if (result.ConflictingBinding is { } conflict)
        {
            return PendingStartMaterializationResult.Unresolvable(
                DurableInboxPoisonCodes.StartBindingIncompatible,
                $"The accepted start intent conflicts with instance '{conflict.InstanceId}'.");
        }

        if (result.ConflictingPendingIntent is not null)
        {
            return PendingStartMaterializationResult.Unresolvable(
                DurableInboxPoisonCodes.StartBindingIncompatible,
                "The accepted start intent conflicts with the durable pending-start binding.");
        }

        return PendingStartMaterializationResult.Materialized(RequireStartedInstance(result));
    }

    private static InstanceId RequireStartedInstance(StartOrGetResult result) =>
        result.InstanceId ?? throw new InvalidOperationException(
            "A successful durable start did not return an instance identity.");

    /// <summary>
    /// Starts the supplied definition version or returns the instance previously started with the same key.
    /// </summary>
    public async Task<DurableWorkflowStartResult> StartOrGetAsync<TInput, TState>(
        string idempotencyKey,
        WorkflowDefinition<TState> definition,
        TInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        RegisterDefinition(definition);

        return await StartOrGetAsync<TInput, TState>(
            idempotencyKey,
            definition.DefinitionId,
            definition.DefinitionVersion,
            input,
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Delivers an instance-targeted event with durable inbox deduplication, then drives the
    /// instance if the delivery unblocked it (DR-031/DR-032). The payload is serialized at
    /// this boundary so the matched fact survives restarts.
    /// </summary>
    public async Task<DurableCommandResult> RaiseEventAsync<TPayload>(
        InstanceId instanceId,
        string eventName,
        CorrelationId correlationId,
        TPayload payload,
        EventId? eventId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        return await RaiseFacadeEventAsync(
            instanceId,
            eventId ?? EventId.Create(Guid.CreateVersion7().ToString()),
            EventName.Create(eventName),
            correlationId,
            timeProvider.GetUtcNow(),
            payload,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<DurableCommandResult> RaiseFacadeEventAsync<TPayload>(
        InstanceId instanceId,
        EventId eventId,
        EventName eventName,
        CorrelationId correlationId,
        DateTimeOffset occurredAt,
        TPayload payload,
        CancellationToken cancellationToken,
        bool driveAfterDelivery = true,
        string? envelopeFingerprint = null,
        InboxMatchSnapshot? inboxMatch = null)
    {
        var serialized = payload is null ? null : payloadSerializer.Serialize(payload);
        var envelope = new DurableEventEnvelope
        {
            EventId = eventId,
            EventName = eventName.Value,
            EventContractVersion = EventContractVersion.Initial.Value,
            CorrelationId = correlationId,
            Payload = serialized?.Payload,
            PayloadContentType = serialized?.ContentType,
            PayloadSchemaDigest = serialized?.SchemaDigest ?? WorkflowWireSchema.Digest(null),
            OccurredAt = occurredAt,
            Route = new DurableEventRouteEnvelope
            {
                Kind = InboxRouteKinds.Direct,
                InstanceId = instanceId
            }
        };
        return await RaiseFacadeEventAsync(
            instanceId,
            envelope,
            cancellationToken,
            driveAfterDelivery,
            envelopeFingerprint,
            inboxMatch).ConfigureAwait(false);
    }

    internal async Task<DurableCommandResult> RaiseFacadeEventAsync(
        InstanceId instanceId,
        DurableEventEnvelope envelope,
        CancellationToken cancellationToken,
        bool driveAfterDelivery = true,
        string? envelopeFingerprint = null,
        InboxMatchSnapshot? inboxMatch = null)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        ArgumentNullException.ThrowIfNull(envelope);
        var command = new Abstractions.Durable.DeliverEventCommand
        {
            CommandId = CommandId.New(),
            InstanceId = instanceId,
            RequestedAt = timeProvider.GetUtcNow(),
            Envelope = envelope,
            EnvelopeFingerprint = envelopeFingerprint ?? DurableEventEnvelopeFingerprint.Create(envelope)
        };
        var result = await commandProcessor.ProcessAsync(command, inboxMatch, cancellationToken).ConfigureAwait(false);
        if (driveAfterDelivery && result.Outcome == DurableCommandOutcome.Committed)
        {
            await driver.DriveAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Delivers an instance-targeted event without a payload.
    /// </summary>
    public Task<DurableCommandResult> RaiseEventAsync(
        InstanceId instanceId,
        string eventName,
        CorrelationId correlationId,
        EventId? eventId = null,
        CancellationToken cancellationToken = default)
    {
        return RaiseEventAsync<object?>(instanceId, eventName, correlationId, null, eventId, cancellationToken);
    }

    /// <summary>
    /// Resolves exactly one active wait by event name and correlation, then delivers through the
    /// normal instance-targeted durable inbox path (EV-010/012).
    /// </summary>
    public async Task<DurableCorrelationRouteResult> RaiseEventByCorrelationAsync<TPayload>(
        string eventName,
        CorrelationId correlationId,
        TPayload payload,
        EventId? eventId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        var matches = await RequiredProjectionStore()
            .FindActiveWaitsAsync(
                definitionId: null,
                EventName.Create(eventName),
                correlationId,
                cancellationToken)
            .ConfigureAwait(false);
        if (matches.Count == 0)
        {
            throw new WorkflowRoutingException(
                $"No active wait matches event '{eventName}' and correlation '{correlationId}'.");
        }

        if (matches.Count > 1)
        {
            throw new WorkflowRoutingException(
                $"Event '{eventName}' and correlation '{correlationId}' match {matches.Count} instances; " +
                "the correlation route requires exactly one active wait.");
        }

        var instanceId = matches[0].InstanceId;
        var result = await RaiseEventAsync(
            instanceId,
            eventName,
            correlationId,
            payload,
            eventId,
            cancellationToken).ConfigureAwait(false);
        return new DurableCorrelationRouteResult(instanceId, result);
    }

    /// <summary>
    /// Explicitly re-arms a parked workflow after its reason-specific precondition is satisfied
    /// (DR-017). Definition registration or checkpoint migration alone never mutates the instance.
    /// </summary>
    public Task<DurableCommandResult> RearmAsync(
        InstanceId instanceId,
        DurableRearmRequest request,
        CancellationToken cancellationToken = default)
    {
        return driver.RearmAsync(instanceId, request, cancellationToken);
    }

    /// <summary>
    /// Drives one instance's pending advancement (start commit, matched wait, fired timer,
    /// committed yield) to its next suspension point. Exposed for driver hosts and tests;
    /// duplicate or stale drive requests are harmless (DR-034 idempotence).
    /// </summary>
    internal Task<DurableSegmentResult> DriveAsync(InstanceId instanceId, CancellationToken cancellationToken)
    {
        return driver.DriveAsync(instanceId, cancellationToken);
    }

    /// <summary>
    /// Drives one instance in an explicit mode. Claimed continuations use
    /// <see cref="DurableDriveMode.Required"/>, which parks driver-owned instances whose bound
    /// definition version is not registered on this host (DR-016).
    /// </summary>
    internal Task<DurableSegmentResult> DriveAsync(
        InstanceId instanceId,
        DurableDriveMode mode,
        CancellationToken cancellationToken)
    {
        return driver.DriveAsync(instanceId, mode, cancellationToken);
    }

    internal Task<DurableSegmentResult> DriveVisitAsync(
        InstanceId instanceId,
        DurableDriveMode mode,
        DurableDriveFailureCursor failureCursor,
        CancellationToken admissionToken,
        CancellationToken cancellationToken) =>
        driver.DriveVisitAsync(instanceId, mode, failureCursor, admissionToken, cancellationToken);

    private IWorkflowProjectionStore RequiredProjectionStore()
    {
        return projectionStore ?? throw new InvalidOperationException(
            "Correlation and definition routing require a durable projection store.");
    }
}

internal enum PendingStartMaterializationDisposition
{
    NotOwned,
    Materialized,
    Unresolvable
}

internal sealed record PendingStartMaterializationResult(
    PendingStartMaterializationDisposition Disposition,
    InstanceId? InstanceId,
    string? PoisonCode,
    string? PoisonDetail)
{
    internal static PendingStartMaterializationResult NotOwned { get; } =
        new(PendingStartMaterializationDisposition.NotOwned, null, null, null);

    internal static PendingStartMaterializationResult Materialized(InstanceId instanceId) =>
        new(PendingStartMaterializationDisposition.Materialized, instanceId, null, null);

    internal static PendingStartMaterializationResult Unresolvable(string code, string detail) =>
        new(PendingStartMaterializationDisposition.Unresolvable, null, code, detail);
}

/// <summary>
/// Result of a durable start-or-get request.
/// </summary>
internal sealed record DurableWorkflowStartResult(
    InstanceId InstanceId,
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion,
    bool Created);

internal sealed record DurableFacadeStartResult(
    InstanceId? InstanceId,
    bool Created,
    StartedWorkflowIdempotencyRecord? ConflictingBinding,
    InboxStartIntentRecord? ConflictingPendingIntent);

/// <summary>
/// Preconditions supplied by an operator when explicitly re-arming a parked durable instance.
/// </summary>
internal sealed record DurableRearmRequest(
    StreamVersion ExpectedStreamVersion,
    bool AcknowledgePoison = false);

/// <summary>
/// Result of routing one durable event to a resolved instance.
/// </summary>
internal sealed record DurableCorrelationRouteResult(
    InstanceId InstanceId,
    DurableCommandResult Result);
