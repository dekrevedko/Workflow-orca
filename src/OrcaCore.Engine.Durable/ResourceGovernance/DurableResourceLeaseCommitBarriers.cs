using System.Collections.ObjectModel;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Engine.Durable.ResourceGovernance;

internal enum DurableResourceLeaseCommitBarrier
{
    WorkflowPendingObligationCommitted,
    GovernanceReservationCommitted,
    WorkflowActivationCommitted,
    GovernanceOwnershipConfirmed
}

internal sealed record DurableResourceLeaseCommitBarrierFact(
    DurableResourceLeaseCommitBarrier Barrier,
    ResourceGovernancePartitionId PartitionId,
    string ObligationId,
    InstanceId InstanceId,
    int Generation,
    string FiberOccurrence,
    string ScopeOccurrence,
    LeaseProtectionToken LeaseProtectionToken,
    long WorkflowVersion,
    long GovernanceVersion,
    IReadOnlyList<DurableResourceLeaseTicketSnapshot> Tickets)
{
    private IReadOnlyList<DurableResourceLeaseTicketSnapshot> tickets = Freeze(Tickets);
    public IReadOnlyList<DurableResourceLeaseTicketSnapshot> Tickets
    {
        get => tickets;
        init => tickets = Freeze(value);
    }

    private static TicketValues Freeze(IReadOnlyList<DurableResourceLeaseTicketSnapshot> values) => new(values);

    // Record equality uses this immutable sequence's value equality, including after with/redecode.
    private sealed class TicketValues(IReadOnlyList<DurableResourceLeaseTicketSnapshot> values)
        : ReadOnlyCollection<DurableResourceLeaseTicketSnapshot>(values
            .OrderBy(ticket => ticket.Pool.Value, StringComparer.Ordinal)
            .ThenBy(ticket => ticket.ProviderGeneration)
            .ThenBy(ticket => ticket.TicketId, StringComparer.Ordinal).ToArray())
    {
        public override bool Equals(object? obj) => obj is TicketValues other && this.SequenceEqual(other);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var ticket in this) hash.Add(ticket);
            return hash.ToHashCode();
        }
    }
}

internal interface IDurableResourceLeaseCertificationGate
{
    ValueTask OnPostCommitAsync(
        DurableResourceLeaseCommitBarrierFact fact,
        CancellationToken cancellationToken = default);
}

internal sealed class NullDurableResourceLeaseCertificationGate
    : IDurableResourceLeaseCertificationGate
{
    internal static NullDurableResourceLeaseCertificationGate Instance { get; } = new();

    private NullDurableResourceLeaseCertificationGate()
    {
    }

    public ValueTask OnPostCommitAsync(
        DurableResourceLeaseCommitBarrierFact fact,
        CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
