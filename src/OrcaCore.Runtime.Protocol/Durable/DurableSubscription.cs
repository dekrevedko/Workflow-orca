namespace OrcaCore.Abstractions.Durable;

/// <summary>One exact concrete member of an initialized subscription.</summary>
public sealed record DurableSubscriptionMember(string EventName, int Version, string WireDigest, string Nominal);

/// <summary>Durable, instance-scoped interest resolved once at initialization.</summary>
public sealed record DurableSubscription(string Name, string? Correlation, string BindingDigest, DurableSubscriptionMember[] Members)
{
    public bool Matches(DurableEventEnvelope envelope) =>
        (Correlation is null || Correlation == envelope.CorrelationId.Value) &&
        Members.Any(m => m.EventName == envelope.EventName && m.Version == envelope.EventContractVersion &&
            m.WireDigest == envelope.PayloadSchemaDigest);
}
