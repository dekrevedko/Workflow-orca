using OrcaCore.Core.Internal;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Outbox;

namespace OrcaCore.Engine.Durable.Internal;

/// <summary>
/// Adapts durable runtime values to application-owned contracts through the exact typed friend
/// boundary declared by OrcaCore.
/// </summary>
internal static class DurableContractAdapter
{
    private const string PendingDefinitionFingerprintPrefix = "pending-definition:";
    internal static object RuntimeDefinition(object definition) =>
        RuntimeMetadata(definition).RuntimeDefinition;

    internal static Type RuntimeStateType(object definition) =>
        RuntimeMetadata(definition).RuntimeStateType;

    internal static WorkflowOutboundEvent WorkflowOutboundEvent(
        DurableWorkflowOutboundEventData data, WorkflowEventContract contract)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(contract);
        // Legacy names are opaque consistency evidence. Only a registered descriptor
        // can select a decoder, including across a wire-compatible CLR rename.
        if (data.EventName != contract.EventName.Value || data.EventContractVersion != contract.Version.Value ||
            data.PayloadSchemaIdentity != data.PayloadTypeName ||
            (data.PayloadTypeName is null) != (contract.BoundPayloadType is null) ||
            data.WireSchemaDigest != WorkflowWireSchema.Digest(contract.BoundPayloadType))
            throw new InvalidOperationException("Workflow-event publication does not match its registered wire contract.");
        return new WorkflowOutboundEvent(
            contract,
            EventId.Create(data.EventId),
            CorrelationId.Create(data.CorrelationId),
            data.CausationEventId is null ? null : EventId.Create(data.CausationEventId),
            data.OccurredAt,
            InstanceId.Parse(data.OriginInstanceId),
            DefinitionId.Parse(data.OriginDefinitionId),
            new DefinitionVersion(data.OriginDefinitionVersion),
            new ReadOnlyMemory<byte>(data.Payload));
    }

    internal static DefinitionRegistrationConflict DefinitionRegistrationConflict(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint existingFingerprint,
        DefinitionFingerprint attemptedFingerprint) =>
        new DefinitionRegistrationConflict(
            definitionId,
            definitionVersion,
            existingFingerprint,
            attemptedFingerprint);

    internal static DurableDefinitionHandle<TInput> DurableDefinitionHandle<TInput>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint,
        Func<TInput, StartIdempotencyKey, CancellationToken,
            ValueTask<WorkflowStartResult<WorkflowInstanceHandle>>> startOrGet,
        Func<InstanceId, CancellationToken, ValueTask<WorkflowInstanceHandle>> getInstance) =>
        new DurableDefinitionHandle<TInput>(
            definitionId,
            definitionVersion,
            definitionFingerprint,
            startOrGet,
            getInstance);

    internal static DurableDefinitionHandle<TInput, TOutput> DurableDefinitionHandle<TInput, TOutput>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint,
        Func<TInput, StartIdempotencyKey, CancellationToken,
            ValueTask<WorkflowStartResult<WorkflowInstanceHandle<TOutput>>>> startOrGet,
        Func<InstanceId, CancellationToken, ValueTask<WorkflowInstanceHandle<TOutput>>> getInstance) =>
        new DurableDefinitionHandle<TInput, TOutput>(
            definitionId,
            definitionVersion,
            definitionFingerprint,
            startOrGet,
            getInstance);

    internal static StartIdempotencyConflict StartIdempotencyConflict(
        StartIdempotencyKey key,
        DefinitionId existingDefinitionId,
        DefinitionVersion existingDefinitionVersion,
        DefinitionFingerprint existingDefinitionFingerprint,
        PayloadFingerprint existingInputFingerprint,
        DefinitionId attemptedDefinitionId,
        DefinitionVersion attemptedDefinitionVersion,
        DefinitionFingerprint attemptedDefinitionFingerprint,
        PayloadFingerprint attemptedInputFingerprint) =>
        new StartIdempotencyConflict(
            key,
            existingDefinitionId,
            existingDefinitionVersion,
            existingDefinitionFingerprint,
            existingInputFingerprint,
            attemptedDefinitionId,
            attemptedDefinitionVersion,
            attemptedDefinitionFingerprint,
            attemptedInputFingerprint);

    internal static StartIdempotencyConflict PendingStartIdempotencyConflict(
        StartIdempotencyKey key,
        Abstractions.Providers.InboxStartBindingConflict conflict) =>
        StartIdempotencyConflict(
            key,
            conflict.ExistingDefinitionId,
            conflict.ExistingDefinitionVersion,
            conflict.ExistingDefinitionFingerprint ?? PendingDefinitionFingerprint(
                conflict.ExistingDefinitionId,
                conflict.ExistingDefinitionVersion),
            conflict.ExistingInputFingerprint,
            conflict.AttemptedDefinitionId,
            conflict.AttemptedDefinitionVersion,
            new DefinitionFingerprint(
                PendingDefinitionFingerprint(
                    conflict.AttemptedDefinitionId,
                    conflict.AttemptedDefinitionVersion)),
            new PayloadFingerprint(conflict.AttemptedInputFingerprint));

    internal static StartIdempotencyConflict PendingStartIdempotencyConflict(
        StartIdempotencyKey key,
        Abstractions.Providers.InboxStartIntentRecord conflict,
        DefinitionId attemptedDefinitionId,
        DefinitionVersion attemptedDefinitionVersion,
        DefinitionFingerprint attemptedDefinitionFingerprint,
        PayloadFingerprint attemptedInputFingerprint) =>
        StartIdempotencyConflict(
            key,
            conflict.DefinitionId,
            conflict.DefinitionVersion,
            conflict.DefinitionFingerprint ?? PendingDefinitionFingerprint(
                conflict.DefinitionId,
                conflict.DefinitionVersion),
            conflict.WorkflowInputFingerprint,
            attemptedDefinitionId,
            attemptedDefinitionVersion,
            attemptedDefinitionFingerprint,
            attemptedInputFingerprint);

    // A callback-only route binds identity/version but has no structural definition to hash.
    // Use one deterministic provisional value until the owning host materializes the exact binding.
    private static string PendingDefinitionFingerprint(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion) =>
        $"{PendingDefinitionFingerprintPrefix}{definitionId.Value:N}:{definitionVersion.Value}";

    internal static StartIdempotencyConflict StartIdempotencyConflict(
        StartIdempotencyKey key,
        DefinitionId existingDefinitionId,
        DefinitionVersion existingDefinitionVersion,
        string existingDefinitionFingerprint,
        string existingInputFingerprint,
        DefinitionId attemptedDefinitionId,
        DefinitionVersion attemptedDefinitionVersion,
        DefinitionFingerprint attemptedDefinitionFingerprint,
        PayloadFingerprint attemptedInputFingerprint) =>
        StartIdempotencyConflict(
            key,
            existingDefinitionId,
            existingDefinitionVersion,
            new DefinitionFingerprint(existingDefinitionFingerprint),
            new PayloadFingerprint(existingInputFingerprint),
            attemptedDefinitionId,
            attemptedDefinitionVersion,
            attemptedDefinitionFingerprint,
            attemptedInputFingerprint);

    internal static PayloadFingerprint PayloadFingerprint(ReadOnlySpan<byte> value)
    {
        var digest = DurableWorkflowInputFingerprint.Create(value);
        return new PayloadFingerprint(digest);
    }

    internal static WorkflowInstanceHandle InstanceHandle(
        InstanceId instanceId,
        Func<CancellationToken, ValueTask<WorkflowInstanceSnapshot>> getSnapshot,
        Func<Type, CancellationToken, ValueTask<object?>> getState,
        Func<CancellationToken, ValueTask<WorkflowCancellationRequestStatus>> requestCancellation,
        Func<CancellationToken, ValueTask<WorkflowTerminationStatus>> terminate,
        Func<CancellationToken, ValueTask<WorkflowInstanceSnapshot>> waitForTerminal) =>
        new WorkflowInstanceHandle(
            instanceId,
            getSnapshot,
            getState,
            requestCancellation,
            terminate,
            waitForTerminal: waitForTerminal);

    internal static WorkflowInstanceHandle<TOutput> InstanceHandle<TOutput>(
        InstanceId instanceId,
        Func<CancellationToken, ValueTask<WorkflowInstanceSnapshot>> getSnapshot,
        Func<Type, CancellationToken, ValueTask<object?>> getState,
        Func<CancellationToken, ValueTask<WorkflowCancellationRequestStatus>> requestCancellation,
        Func<CancellationToken, ValueTask<WorkflowTerminationStatus>> terminate,
        Func<CancellationToken, ValueTask<WorkflowOutputResult<TOutput>>> getOutput,
        Func<CancellationToken, ValueTask<TOutput>> waitForOutput,
        Func<CancellationToken, ValueTask<WorkflowInstanceSnapshot>> waitForTerminal) =>
        new WorkflowInstanceHandle<TOutput>(
            instanceId,
            getSnapshot,
            getState,
            requestCancellation,
            terminate,
            getOutput,
            waitForOutput,
            waitForTerminal: waitForTerminal);

    internal static AuthoredLocation AuthoredLocation(string value) => new(value);

    internal static FailureOccurrence RootFailureOccurrence() => new FailureOccurrence.Root();

    internal static WorkflowFailure WorkflowFailure(
        string code,
        string message,
        AuthoredLocation authoredLocation,
        FailureOccurrence occurrence,
        IReadOnlyList<WorkflowFailure> causes) =>
        new WorkflowFailure(
            code,
            message,
            authoredLocation,
            occurrence,
            causes);

    internal static AmbiguousWaitRegistrationException AmbiguousWait(
        DefinitionId definitionId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId) =>
        new AmbiguousWaitRegistrationException(
            definitionId,
            eventContract,
            correlationId);

    internal static WorkflowInstanceNotFoundException InstanceNotFound(InstanceId instanceId) =>
        new(instanceId);

    internal static WorkflowDefinitionNotRegisteredException DefinitionNotRegistered(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        DefinitionFingerprint definitionFingerprint) =>
        new WorkflowDefinitionNotRegisteredException(
            definitionId,
            definitionVersion,
            definitionFingerprint);

    internal static WorkflowDefinitionHostCompatibilityException HostCompatibility(
        DefinitionHostCompatibilityFailure failure) =>
        new WorkflowDefinitionHostCompatibilityException(failure);

    internal static WorkflowDefinitionRegistrationConflictException RegistrationConflict(
        DefinitionRegistrationConflict conflict) =>
        new WorkflowDefinitionRegistrationConflictException(conflict);

    internal static WorkflowInstanceDefinitionMismatchException InstanceDefinitionMismatch(
        InstanceId instanceId,
        DefinitionId expectedDefinitionId,
        DefinitionId actualDefinitionId) =>
        new WorkflowInstanceDefinitionMismatchException(
            instanceId,
            expectedDefinitionId,
            actualDefinitionId);

    internal static WorkflowStateTypeMismatchException StateTypeMismatch(
        InstanceId instanceId,
        Type actualType,
        Type requestedType) =>
        new WorkflowStateTypeMismatchException(
            instanceId,
            actualType,
            requestedType);

    internal static WorkflowStateUnavailableException StateUnavailable(InstanceId instanceId) =>
        new WorkflowStateUnavailableException(instanceId);

    internal static WorkflowOutputUnavailableException OutputUnavailable(
        WorkflowInstanceStatus status,
        WorkflowFailure? failure) =>
        new WorkflowOutputUnavailableException(
            status,
            failure);

    internal static LeaseLostException LeaseLost(
        LeaseProtectionToken protectionToken,
        IReadOnlyList<ResourcePoolName> missingPools) =>
        new LeaseLostException(
            protectionToken,
            missingPools);

    internal static ResourcePoolNotConfiguredException ResourcePoolsNotConfigured(
        IReadOnlyList<ResourcePoolName> missingPools) =>
        new ResourcePoolNotConfiguredException(missingPools);

    internal static WorkflowWaitTimeoutException SubscriptionTimeout(EventName name, CorrelationId? correlationId) =>
        new(name, correlationId);

    internal static WorkflowWaitTimeoutException WaitTimeout(
        WorkflowEventContract eventContract,
        CorrelationId correlationId) =>
        new WorkflowWaitTimeoutException(
            eventContract,
            correlationId);

    internal static StepAttemptTimeoutException StepTimeout(
        StepOperationId operationId,
        int attemptNumber,
        TimeSpan timeout) =>
        new StepAttemptTimeoutException(
            operationId,
            attemptNumber,
            timeout);

    internal static WorkflowDeadlineExceededException WorkflowDeadline(DateTimeOffset deadline) =>
        new(deadline);

    internal static WorkflowDefinitionException DefinitionException(
        string message,
        Exception? innerException = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        var detail = innerException is null ? message : $"{message} {innerException.Message}";
        var location = AuthoredLocation("workflow:$");
        var diagnostic = new WorkflowDiagnostic(
            "SFE-AUTH-CAP-001",
            WorkflowDiagnosticSeverity.Error,
            location,
            Array.Empty<AuthoredLocation>(),
            detail);
        return new WorkflowDefinitionException([diagnostic]);
    }

    private static IWorkflowDefinitionRuntimeMetadata RuntimeMetadata(object definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition as IWorkflowDefinitionRuntimeMetadata ??
            throw new ArgumentException(
                "The definition does not expose the approved runtime metadata contract.",
                nameof(definition));
    }

}
