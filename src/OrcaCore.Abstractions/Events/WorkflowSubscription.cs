using System.Security.Cryptography;

namespace OrcaCore;

/// <summary>A named, closed family of concrete event readers shared by workflow instances.</summary>
public sealed class WorkflowSubscription<T>
{
    private WorkflowSubscription(EventName name, WorkflowEventContract[] contracts) =>
        Binding = new SubscriptionBinding(name, typeof(T), contracts);

    internal SubscriptionBinding Binding { get; }

    /// <summary>Gets the ordinal declaration name within the workflow definition.</summary>
    public EventName Name => Binding.Name;

    /// <summary>Begins a family with one concrete event contract.</summary>
    public static WorkflowSubscription<T> For<TMember>(EventName name, WorkflowEventContract<TMember> member)
        where TMember : T
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(member);
        return new(name, [member]);
    }

    /// <summary>Returns a new family that also accepts this concrete event contract.</summary>
    public WorkflowSubscription<T> Or<TMember>(WorkflowEventContract<TMember> member)
        where TMember : T
    {
        ArgumentNullException.ThrowIfNull(member);
        return new(Name, [.. Binding.Contracts, member]);
    }
}

// Keep type bindings local. The digest is a verifier, never a source of reader types.
internal sealed class SubscriptionBinding
{
    private readonly Lazy<string> digest;

    internal SubscriptionBinding(EventName name, Type family, WorkflowEventContract[] contracts)
    {
        Name = name;
        Family = family;
        Contracts = Array.AsReadOnly(contracts.OrderBy(c => c.EventName.Value, StringComparer.Ordinal)
            .ThenBy(c => c.Version.Value).ToArray());
        // Do not resolve metadata or seal the generated resolver while constructing the authoring graph.
        digest = new Lazy<string>(ComputeDigest);
    }

    internal EventName Name { get; }
    internal Type Family { get; }
    internal IReadOnlyList<WorkflowEventContract> Contracts { get; }
    internal string Digest => digest.Value;

    internal bool Equivalent(SubscriptionBinding other) =>
        Name.Equals(other.Name) && Family == other.Family &&
        Contracts.Count == other.Contracts.Count &&
        Contracts.Zip(other.Contracts).All(pair => pair.First.Equals(pair.Second) &&
            pair.First.BoundPayloadType == pair.Second.BoundPayloadType);

    private string ComputeDigest()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("orcacore-subscription-v1");
        WriteOrdinal(Name.Value);
        writer.Write(WorkflowWireSchema.Nominal(Family));
        writer.Write(Contracts.Count);
        foreach (var member in Contracts)
        {
            WriteOrdinal(member.EventName.Value);
            writer.Write(member.Version.Value);
            writer.Write(WorkflowWireSchema.Nominal(member.BoundPayloadType));
            writer.Write(WorkflowWireSchema.Digest(member.BoundPayloadType));
        }
        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length))));

        void WriteOrdinal(string value)
        {
            writer.Write(value.Length);
            foreach (var unit in value) writer.Write((ushort)unit);
        }
    }
}
