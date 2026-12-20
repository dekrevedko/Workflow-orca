using OrcaCore.Internal;

namespace OrcaCore;

/// <summary>
/// Provides the fixed-codec event value that resumed a workflow step.
/// </summary>
public sealed class EventEnvelope
{
    private readonly byte[] payload;
    private readonly string? payloadTypeBinding;
    private readonly bool strictDurableBinding;
    private readonly string? payloadSchemaDigest;
    private readonly string? subscriptionBindingDigest;

    internal EventEnvelope(
        EventId eventId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        DateTimeOffset occurredAt,
        ReadOnlyMemory<byte> payload)
        : this(eventId, eventContract, correlationId, occurredAt, payload, null)
    {
    }

    internal EventEnvelope(
        EventId eventId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        DateTimeOffset occurredAt,
        ReadOnlyMemory<byte> payload,
        EventId? causationEventId)
        : this(eventId, eventContract, correlationId, occurredAt, payload, causationEventId, null, false)
    {
    }

    internal EventEnvelope(
        EventId eventId,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        DateTimeOffset occurredAt,
        ReadOnlyMemory<byte> payload,
        EventId? causationEventId,
        string? payloadTypeBinding,
        bool strictDurableBinding,
        string? payloadSchemaDigest = null,
        string? subscriptionBindingDigest = null)
    {
        EventId = eventId ?? throw new ArgumentNullException(nameof(eventId));
        EventContract = eventContract ?? throw new ArgumentNullException(nameof(eventContract));
        CorrelationId = correlationId ?? throw new ArgumentNullException(nameof(correlationId));
        CausationEventId = causationEventId;
        if (occurredAt == default)
        {
            throw new ArgumentException("Occurrence time must be non-default.", nameof(occurredAt));
        }

        OccurredAt = occurredAt.ToUniversalTime();
        this.payload = payload.ToArray();
        this.payloadTypeBinding = payloadTypeBinding;
        this.strictDurableBinding = strictDurableBinding;
        this.payloadSchemaDigest = payloadSchemaDigest;
        this.subscriptionBindingDigest = subscriptionBindingDigest;
        if (strictDurableBinding) ResumedPayloadBinding.Validate(payloadTypeBinding);
    }

    /// <summary>Gets the event identity used for deduplication.</summary>
    public EventId EventId { get; }

    /// <summary>Gets the event descriptor matched against the active wait.</summary>
    public WorkflowEventContract EventContract { get; }

    /// <summary>Gets the request-reply correlation identity.</summary>
    public CorrelationId CorrelationId { get; }

    /// <summary>Gets the optional inbound event that caused this event.</summary>
    public EventId? CausationEventId { get; }

    /// <summary>Gets when the event occurred.</summary>
    public DateTimeOffset OccurredAt { get; }

    /// <summary>Materializes a detached payload through the fixed workflow-value codec.</summary>
    public TPayload GetPayload<TPayload>(WorkflowEventContract<TPayload> eventContract)
    {
        ArgumentNullException.ThrowIfNull(eventContract);
        if (!EventContract.Equals(eventContract) ||
            (EventContract.BoundPayloadType is { } boundPayloadType &&
             boundPayloadType != eventContract.BoundPayloadType))
        {
            throw new ArgumentException(
                "The requested payload descriptor does not match the resumed event name, version, and bound payload type.",
                nameof(eventContract));
        }

        if (payload.Length == 0)
        {
            throw new InvalidOperationException("The resumed event does not contain a payload.");
        }

        if ((strictDurableBinding || subscriptionBindingDigest is not null) && (!ResumedPayloadBinding.Allows(payloadTypeBinding, eventContract) ||
            payloadSchemaDigest != WorkflowWireSchema.Digest(typeof(TPayload))))
        {
            throw new ArgumentException("The requested payload type has no matching durable awaited binding.", nameof(eventContract));
        }

        return (TPayload)FixedWorkflowValueCodec.Deserialize(payload, typeof(TPayload))!;
    }

    /// <summary>Decodes the verified concrete member and projects it into its declared family.</summary>
    public T GetPayload<T>(WorkflowSubscription<T> subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var binding = subscription.Binding;
        var member = binding.Contracts.FirstOrDefault(c => c.Equals(EventContract));
        if (subscriptionBindingDigest is null || member?.BoundPayloadType is not { } type ||
            (EventContract.BoundPayloadType is { } selected && selected != type) ||
            !ResumedPayloadBinding.Allows(payloadTypeBinding, member))
            throw Mismatch();

        try
        {
            if (binding.Digest != subscriptionBindingDigest || WorkflowWireSchema.Digest(type) != payloadSchemaDigest)
                throw Mismatch();
        }
        catch (NotSupportedException error)
        {
            // A different declaration can include a type with no generated metadata on this host.
            throw Mismatch(error);
        }

        if (payload.Length == 0) throw new InvalidOperationException("The resumed event does not contain a payload.");
        return (T)FixedWorkflowValueCodec.Deserialize(payload, type)!;

        static ArgumentException Mismatch(Exception? cause = null) =>
            new("The requested subscription does not match the resumed event and its declared readers.",
                nameof(subscription), cause);
    }
}
