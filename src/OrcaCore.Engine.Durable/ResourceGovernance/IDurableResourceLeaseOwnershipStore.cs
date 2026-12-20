using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.ResourceGovernance;

// Semantic selected-mode protocol. This is not a certification hook or a provider API.
internal interface IDurableResourceLeaseOwnershipStore
{
    string? Partition => null;
    IInstanceAuthorityStore? Authority => null;
    Task<DurableResourceLeaseAcquireResult> AcquireWithProvenanceAsync(ResourcePoolAcquireRequest request, CancellationToken cancellationToken);
    ValueTask<bool> HasReservationAsync(DurableResourceLeaseOwner owner, CancellationToken cancellationToken);
    ValueTask<DurableResourceLeasePosition> ReadPositionAsync(CancellationToken cancellationToken);
    ValueTask<DurableResourceLeaseProof?> ReadReservationAsync(DurableResourceLeaseOwner owner,
        IReadOnlyList<ResourcePoolTicket> expectedTickets, long expectedWorkflowVersion, CancellationToken cancellationToken);
    ValueTask<DurableResourceLeaseConfirmation?> ConfirmOwnershipAsync(DurableResourceLeaseOwner owner,
        long expectedWorkflowVersion, IReadOnlyList<ResourcePoolTicket> expectedTickets, CancellationToken cancellationToken);
}

internal sealed record DurableResourceLeaseOwner(InstanceId InstanceId, int Generation, string ObligationId,
    string FiberOccurrence, string ScopeOccurrence, string HolderKey, string ProtectionToken);
internal sealed record DurableResourceLeasePosition(ResourceGovernancePartitionId PartitionId, long Version);
internal sealed record DurableResourceLeaseProof(DurableResourceLeaseOwner Owner, DurableResourceLeasePosition Position,
    long? WorkflowVersion, IReadOnlyList<ResourcePoolTicket> Tickets);
internal sealed record DurableResourceLeaseConfirmation(DurableResourceLeaseProof Proof, bool Created);

internal sealed record DurableResourceLeaseAcquireResult(ResourcePoolAcquireResult Result, DurableResourceLeaseProof? Proof)
{
    public static implicit operator DurableResourceLeaseAcquireResult(ResourcePoolAcquireResult result) => new(result, null);
}
