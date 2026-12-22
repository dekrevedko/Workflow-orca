using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Abstractions.Providers;

// InMemory and the SQL Server state engine use the same normalized identity
// and copy semantics. Each store still selects and commits its own records.
internal static class InboxStoreRules
{
    internal static void ValidateHandoffFailureArguments(
        int expectedFailureCount,
        int maxFailureCount,
        string code)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedFailureCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFailureCount);
        if (expectedFailureCount >= maxFailureCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(expectedFailureCount),
                expectedFailureCount,
                "The observed failure count must be below the terminal failure count.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(code);
    }

    internal static InboxRouteKey CreateInboxRoute(DurableEventEnvelope envelope) =>
        envelope.Route.Kind switch
        {
            InboxRouteKinds.Direct => InboxRouteKey.Direct(
                envelope.Route.InstanceId ?? throw new InvalidOperationException("A direct inbox route requires an instance."),
                EventName.Create(envelope.EventName),
                new EventContractVersion(envelope.EventContractVersion),
                envelope.CorrelationId),
            InboxRouteKinds.Correlation => InboxRouteKey.Correlation(
                envelope.Route.DefinitionId ?? throw new InvalidOperationException("A correlation inbox route requires a definition."),
                EventName.Create(envelope.EventName),
                new EventContractVersion(envelope.EventContractVersion),
                envelope.CorrelationId),
            _ => throw new NotSupportedException(
                $"Inbox buffering for route '{envelope.Route.Kind}' is owned by a later Section 7B task.")
        };

    internal static InboxAcceptanceCommitResult ClassifyInboxAcceptance(
        InboxRecord existing,
        string envelopeFingerprint) =>
        new(
            string.Equals(existing.EnvelopeFingerprint, envelopeFingerprint, StringComparison.Ordinal)
                ? InboxAcceptanceCommitDisposition.Duplicate
                : InboxAcceptanceCommitDisposition.Conflict,
            CloneInboxRecord(existing));

    internal static void ValidateStartOrDeliverRoute(InboxStartOrDeliverAcceptance request)
    {
        var route = request.Acceptance.Envelope.Route;
        if (!string.Equals(route.Kind, InboxRouteKinds.StartOrDeliver, StringComparison.Ordinal) ||
            !Equals(route.DefinitionId, request.DefinitionId) ||
            !Equals(route.DefinitionVersion, request.DefinitionVersion) ||
            !string.Equals(route.StartIdempotencyKey, request.StartIdempotencyKey, StringComparison.Ordinal) ||
            !string.Equals(route.WorkflowInputContentType, request.WorkflowInputContentType, StringComparison.Ordinal) ||
            route.WorkflowInputPayload is null ||
            !route.WorkflowInputPayload.AsSpan().SequenceEqual(request.WorkflowInputPayload))
        {
            throw new ArgumentException(
                "Start-or-deliver acceptance must match the normalized envelope route.",
                nameof(request));
        }
    }

    internal static bool MatchesStartBinding(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        string inputFingerprint,
        string? inputSchemaDigest,
        InboxStartOrDeliverAcceptance request) =>
        inputSchemaDigest == request.Acceptance.Envelope.Route.WorkflowInputSchemaDigest &&
        definitionId.Equals(request.DefinitionId) &&
        definitionVersion.Equals(request.DefinitionVersion) &&
        string.Equals(inputFingerprint, request.WorkflowInputFingerprint, StringComparison.Ordinal);

    internal static bool IsTerminal(WorkflowInstanceStatus status) =>
        status is WorkflowInstanceStatus.Completed or
            WorkflowInstanceStatus.Failed or
            WorkflowInstanceStatus.TimedOut or
            WorkflowInstanceStatus.Cancelled or
            WorkflowInstanceStatus.Terminated;

    internal static InboxStartIntentRecord CloneStartIntent(InboxStartIntentRecord intent) =>
        intent with { WorkflowInputPayload = [.. intent.WorkflowInputPayload] };

    internal static InboxRecord CloneInboxRecord(InboxRecord record)
    {
        return record with
        {
            Envelope = CloneEnvelope(record.Envelope),
            Route = record.Route
        };
    }

    internal static DurableEventEnvelope? CloneEnvelope(DurableEventEnvelope? envelope)
    {
        return envelope is null
            ? null
            : envelope with
            {
                Payload = envelope.Payload is null ? null : [.. envelope.Payload],
                Route = envelope.Route with
                {
                    WorkflowInputPayload = envelope.Route.WorkflowInputPayload is null
                        ? null
                        : [.. envelope.Route.WorkflowInputPayload]
                }
            };
    }
}
