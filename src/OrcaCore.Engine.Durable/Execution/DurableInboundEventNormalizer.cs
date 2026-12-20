using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Execution;

internal static class DurableInboundEventNormalizer
{
    internal static NormalizedDurableInboundEvent Normalize(WorkflowInboundEvent inboundEvent)
    {
        ArgumentNullException.ThrowIfNull(inboundEvent);
        var bytes = inboundEvent.PayloadBytes;
        return bytes.IsEmpty
            ? Create(inboundEvent, payloadContentType: null, payload: null)
            : Create(inboundEvent, JsonWorkflowPayloadSerializer.JsonContentType, bytes.ToArray());
    }

    private static NormalizedDurableInboundEvent Create(
        WorkflowInboundEvent inboundEvent,
        string? payloadContentType,
        byte[]? payload)
    {
        var envelope = new DurableEventEnvelope
        {
            EventId = inboundEvent.EventId,
            EventName = inboundEvent.EventContract.EventName.Value,
            EventContractVersion = inboundEvent.EventContract.Version.Value,
            CorrelationId = inboundEvent.CorrelationId,
            CausationEventId = inboundEvent.CausationEventId,
            OccurredAt = inboundEvent.OccurredAt.ToUniversalTime(),
            Route = NormalizeRoute(inboundEvent),
            PayloadContentType = payloadContentType,
            PayloadSchemaDigest = WorkflowWireSchema.Digest(inboundEvent.EventContract.BoundPayloadType),
            Payload = payload
        };
        return new NormalizedDurableInboundEvent(
            envelope,
            DurableEventEnvelopeFingerprint.Create(envelope));
    }

    private static DurableEventRouteEnvelope NormalizeRoute(WorkflowInboundEvent inboundEvent)
    {
        return inboundEvent.Route switch
        {
            WorkflowEventRoute.Direct direct => new DurableEventRouteEnvelope
            {
                Kind = InboxRouteKinds.Direct,
                InstanceId = direct.InstanceId
            },
            WorkflowEventRoute.Correlation correlation => new DurableEventRouteEnvelope
            {
                Kind = InboxRouteKinds.Correlation,
                DefinitionId = correlation.DefinitionId
            },
            WorkflowEventRoute.Subscriptions shared => new DurableEventRouteEnvelope
            {
                Kind = InboxRouteKinds.Subscriptions,
                DefinitionId = shared.ReplyDefinitionId
            },
            WorkflowEventRoute.DefinitionFanout fanout => new DurableEventRouteEnvelope
            {
                Kind = InboxRouteKinds.DefinitionFanout,
                DefinitionId = fanout.DefinitionId
            },
            IWorkflowEventRouteNormalizer start => new DurableEventRouteEnvelope
            {
                Kind = InboxRouteKinds.StartOrDeliver,
                DefinitionId = start.DefinitionId,
                DefinitionVersion = start.DefinitionVersion,
                StartIdempotencyKey = start.StartIdempotencyKey.Value,
                WorkflowInputContentType = JsonWorkflowPayloadSerializer.JsonContentType,
                WorkflowInputSchemaDigest = WorkflowWireSchema.Digest(start.InputType),
                WorkflowInputPayload = inboundEvent.StartInputBytes.ToArray()
            },
            _ => throw new ArgumentOutOfRangeException(nameof(inboundEvent), "The event route is not supported.")
        };
    }
}

internal sealed record NormalizedDurableInboundEvent(
    DurableEventEnvelope Envelope,
    string Fingerprint);
