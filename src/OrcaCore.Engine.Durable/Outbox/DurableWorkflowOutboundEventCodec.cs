using System.Security.Cryptography;
using System.Text.Json;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;

namespace OrcaCore.Engine.Durable.Outbox;

internal sealed record DurableWorkflowOutboundEventData(
    string EventName,
    int EventContractVersion,
    string? PayloadTypeName,
    string? PayloadSchemaIdentity,
    string EventId,
    string CorrelationId,
    string? CausationEventId,
    DateTimeOffset OccurredAt,
    string OriginInstanceId,
    string OriginDefinitionId,
    int OriginDefinitionVersion,
    byte[] Payload,
    string? WireSchemaDigest = null);

internal static class DurableWorkflowOutboundEventCodec
{
    internal const int DefaultFailureLimit = 5;

    internal static OutboxWrite Publication(DurableWorkflowOutboundEventData data,
        DurableDefinitionRegistry? definitions)
    {
        var payload = Encode(data);
        return new OutboxWrite(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, payload)
        {
            WorkerEnqueuedAt = data.OccurredAt,
            WorkerWriterKey = definitions?.Contracts is null ? null :
                WorkerCapabilities.WriterKey(data.EventName, data.EventContractVersion, data.WireSchemaDigest!),
            Destination = definitions?.WorkflowEventDestination,
            FailureLimit = definitions?.WorkflowEventFailureLimit ?? DefaultFailureLimit,
            EventIdentity = data.EventId,
            EventVersion = data.EventContractVersion,
            ContentDigest = Convert.ToHexStringLower(SHA256.HashData(payload))
        };
    }

    internal static byte[] Encode(DurableWorkflowOutboundEventData outboundEvent)
    {
        ArgumentNullException.ThrowIfNull(outboundEvent);
        return JsonSerializer.SerializeToUtf8Bytes(outboundEvent);
    }

    internal static DurableWorkflowOutboundEventData Decode(ReadOnlySpan<byte> payload)
    {
        var outboundEvent = JsonSerializer.Deserialize<DurableWorkflowOutboundEventData>(payload) ??
            throw new InvalidOperationException("The workflow-event outbox payload is empty.");
        ArgumentException.ThrowIfNullOrWhiteSpace(outboundEvent.EventName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outboundEvent.EventContractVersion);
        if (outboundEvent.PayloadTypeName is { } payloadTypeName)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(payloadTypeName);
            ArgumentException.ThrowIfNullOrWhiteSpace(outboundEvent.PayloadSchemaIdentity);
        }
        else if (outboundEvent.PayloadSchemaIdentity is not null)
        {
            throw new InvalidOperationException(
                "A payloadless workflow-event outbox record cannot carry a payload schema identity.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(outboundEvent.EventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(outboundEvent.CorrelationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(outboundEvent.OriginInstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(outboundEvent.OriginDefinitionId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outboundEvent.OriginDefinitionVersion);
        ArgumentNullException.ThrowIfNull(outboundEvent.Payload);
        if (outboundEvent.OccurredAt == default)
        {
            throw new InvalidOperationException("The workflow-event outbox occurrence time is missing.");
        }

        return outboundEvent;
    }
}
