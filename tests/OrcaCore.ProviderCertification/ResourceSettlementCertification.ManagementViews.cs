using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    // Only the selected receipt observation changes. The semantic ownership port and all writes remain native.
    private sealed class ManagementReceiptView(IResourcePoolStore inner, LeaseProtectionToken target) : IResourcePoolStore, IDurableResourceLeaseOwnershipStore
    {
        internal Func<ResourcePoolReleaseEvidence, ResourcePoolReleaseEvidence>? Rewrite;
        internal IReadOnlyList<ResourcePoolSnapshot>? PoolSample;
        internal int DecoratedReads;
        internal int PoolSampleReads;
        private IDurableResourceLeaseOwnershipStore Ownership => (IDurableResourceLeaseOwnershipStore)inner;
        public Task UpsertPoolAsync(ResourcePoolDefinition definition, CancellationToken ct) => inner.UpsertPoolAsync(definition, ct);
        public Task<ResourcePoolAcquireResult> AcquireAsync(ResourcePoolAcquireRequest request, CancellationToken ct) => inner.AcquireAsync(request, ct);
        public Task<ResourcePoolReleaseResult> ReleaseAsync(ResourcePoolReleaseRequest request, CancellationToken ct) => inner.ReleaseAsync(request, ct);
        public Task<Option<ResourcePoolSnapshot>> GetPoolAsync(string pool, CancellationToken ct) => inner.GetPoolAsync(pool, ct);
        public Task<IReadOnlyList<ResourcePoolSnapshot>> ListPoolsAsync(CancellationToken ct)
        {
            if (PoolSample is not { } sample) return inner.ListPoolsAsync(ct);
            PoolSampleReads++; return Task.FromResult(sample);
        }
        public Task<ResourcePoolExpiryResult> ExpireTicketsAsync(DateTimeOffset now, CancellationToken ct) => inner.ExpireTicketsAsync(now, ct);
        public Task<Option<LeaseProtectionToken>> GetConfirmationBindingAsync(StopConfirmationId id, CancellationToken ct = default) => inner.GetConfirmationBindingAsync(id, ct);
        public Task<ResourcePoolStopConfirmationStatus> ConfirmAndReleaseAsync(ResourcePoolStopConfirmationRequest request, CancellationToken ct = default) => inner.ConfirmAndReleaseAsync(request, ct);
        public Task PurgeReleaseEvidenceAsync(InstanceId instance, CancellationToken ct = default) => inner.PurgeReleaseEvidenceAsync(instance, ct);
        public async Task<Option<ResourcePoolReleaseEvidence>> GetReleaseEvidenceAsync(LeaseProtectionToken token, CancellationToken ct = default)
        {
            var actual = await inner.GetReleaseEvidenceAsync(token, ct);
            if (!actual.HasValue || !target.Equals(token) || Rewrite is null) return actual;
            var shown = Rewrite(actual.Value); DecoratedReads++;
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-controlled-receipt-observation", actual = actual.Value, shown }));
            return Option<ResourcePoolReleaseEvidence>.Some(shown);
        }
        Task<DurableResourceLeaseAcquireResult> IDurableResourceLeaseOwnershipStore.AcquireWithProvenanceAsync(ResourcePoolAcquireRequest request, CancellationToken ct) => Ownership.AcquireWithProvenanceAsync(request, ct);
        ValueTask<bool> IDurableResourceLeaseOwnershipStore.HasReservationAsync(DurableResourceLeaseOwner owner, CancellationToken ct) => Ownership.HasReservationAsync(owner, ct);
        ValueTask<DurableResourceLeasePosition> IDurableResourceLeaseOwnershipStore.ReadPositionAsync(CancellationToken ct) => Ownership.ReadPositionAsync(ct);
        ValueTask<DurableResourceLeaseProof?> IDurableResourceLeaseOwnershipStore.ReadReservationAsync(DurableResourceLeaseOwner owner, IReadOnlyList<ResourcePoolTicket> tickets, long expectedW, CancellationToken ct) => Ownership.ReadReservationAsync(owner, tickets, expectedW, ct);
        ValueTask<DurableResourceLeaseConfirmation?> IDurableResourceLeaseOwnershipStore.ConfirmOwnershipAsync(DurableResourceLeaseOwner owner, long expectedW, IReadOnlyList<ResourcePoolTicket> tickets, CancellationToken ct) => Ownership.ConfirmOwnershipAsync(owner, expectedW, tickets, ct);
    }
}
