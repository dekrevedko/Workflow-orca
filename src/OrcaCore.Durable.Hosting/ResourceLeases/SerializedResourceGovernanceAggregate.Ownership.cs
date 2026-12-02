using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Hosting.ResourceLeases;

internal sealed partial class SerializedResourceGovernanceAggregate
{
    private async Task<ScopedRequestRead?> CanonicalScopedRequestAsync(ResourcePoolAcquireRequest request,
        CancellationToken cancellationToken)
    {
        if (workflows is null) return null;
        var checkpoint = await workflows.LoadCheckpointAsync(request.HolderInstanceId, cancellationToken).ConfigureAwait(false);
        if (!checkpoint.HasValue || checkpoint.Value.ContentType != DurableExecutionEnvelopeV2.ContentType ||
            DurableScopedReservationRecovery.IsTerminal(checkpoint.Value) || checkpoint.Value.Status == WorkflowInstanceStatus.CancellationRequested) return null;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload);
        var lease = envelope.OwnedObligations.SingleOrDefault(o => o.Kind == DurableOwnedObligationKind.Resource &&
            o.HolderKey == request.HolderKey && o.ProtectionToken == request.ProtectionToken!.Value &&
            o.LeasePhase is ("Queued" or "PendingCommit" or "Held" or "ReviewMarked" or "AmbiguousHeld"));
        if (lease is null || !envelope.InstanceId.Equals(request.HolderInstanceId) ||
            !envelope.Fibers.Any(f => f.FiberId == lease.FiberId && f.OwningScopeId == lease.ScopeId &&
                f.Phase is not (DurableFiberPhase.Completed or DurableFiberPhase.Failed or DurableFiberPhase.Cancelled)) ||
            !SameRequirements(request.Requirements, lease.LeaseRequirements) ||
            request.FiberId is { } fiber && fiber.Value != lease.FiberId ||
            request.ScopeId is { } scope && scope.Value != lease.ScopeId) return null;
        // Older internal callers omitted optional routing. Fill only absent values from W.
        return new(request with { FiberId = new FiberId(lease.FiberId), ScopeId = lease.ScopeId is null ? null : new ScopeId(lease.ScopeId) },
            Owner(envelope, lease), checkpoint.Value.StreamVersion.Value);
    }

    private static bool SameRequirements(IReadOnlyList<ResourcePoolRequirement> left, IReadOnlyList<ResourcePoolRequirement> right) =>
        left.Count == right.Count && left.OrderBy(r => r.PoolName, StringComparer.Ordinal)
            .SequenceEqual(right.OrderBy(r => r.PoolName, StringComparer.Ordinal));

    private static bool RequestMatchesProof(ResourcePoolAcquireRequest request, LeaseProofDocument proof) =>
        request.HolderInstanceId.ToString() == proof.InstanceId && request.HolderKey == proof.HolderKey &&
        request.ProtectionToken?.Value == proof.ProtectionToken && request.FiberId?.Value == proof.FiberOccurrence &&
        (request.ScopeId?.Value ?? "root") == proof.ScopeOccurrence &&
        SameRequirements(request.Requirements, proof.Requirements.Select(r => new ResourcePoolRequirement(r.PoolName, r.Units)).ToArray());

    private async ValueTask ReportPromotionsAsync(string operation, GovernanceDocument committed, long version,
        CancellationToken cancellationToken)
    {
        if (operation == "reservation-granted" || promotionGate is null ||
            ReferenceEquals(promotionGate, NullDurableResourceLeaseCertificationGate.Instance)) return;
        // Freeze the entire winning batch before the first callback. The optional
        // host gate is immutable and never enters a provider transaction/lock.
        var facts = committed.ReservationProvenance.Where(p => p.GovernanceVersion == version).Select(proof =>
            new DurableResourceLeaseCommitBarrierFact(DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted,
                options.PartitionId, proof.ObligationId, InstanceId.Parse(proof.InstanceId), proof.Generation,
                proof.FiberOccurrence, proof.ScopeOccurrence, LeaseProtectionToken.Parse(proof.ProtectionToken),
                proof.WorkflowVersion, proof.GovernanceVersion, proof.Tickets.Select(t => new DurableResourceLeaseTicketSnapshot(
                    t.TicketId, ResourcePoolName.Create(t.PoolName), t.Units, t.ProviderGeneration,
                    t.ReviewDeadline ?? DateTimeOffset.MaxValue, t.ReviewMarked)).ToArray())).ToArray();
        foreach (var fact in facts) await promotionGate.OnPostCommitAsync(fact, cancellationToken).ConfigureAwait(false);
    }

    async ValueTask<bool> IDurableResourceLeaseOwnershipStore.HasReservationAsync(DurableResourceLeaseOwner owner, CancellationToken cancellationToken)
    {
        var (_, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        // A recovery hint only. Exact authoritative replay revalidates before any W/G write.
        return state.ReservationProvenance.Any(p => p.ProtectionToken == owner.ProtectionToken) ||
            TicketsFor(state, owner.InstanceId, owner.HolderKey).Length != 0;
    }

    async ValueTask<DurableResourceLeasePosition> IDurableResourceLeaseOwnershipStore.ReadPositionAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var (version, _) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        return new(options.PartitionId, version);
    }

    async ValueTask<DurableResourceLeaseProof?> IDurableResourceLeaseOwnershipStore.ReadReservationAsync(
        DurableResourceLeaseOwner owner, IReadOnlyList<ResourcePoolTicket> expectedTickets, long expectedWorkflowVersion, CancellationToken cancellationToken)
    {
        var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        var actual = TicketsFor(state, owner.InstanceId, owner.HolderKey);
        if (!ExactTickets(actual, expectedTickets) || actual.Any(t => !TicketOwnerMatches(t, owner))) return null;
        var stored = state.ReservationProvenance.SingleOrDefault(p => p.ProtectionToken == owner.ProtectionToken);
        if (stored is not null)
        {
            if (ProofOwner(stored) != owner || stored.WorkflowVersion > expectedWorkflowVersion || !ExactTickets(stored.Tickets, expectedTickets))
                throw new InvalidOperationException("Reservation provenance conflicts with the lease occurrence.");
            return MaterializeProof(stored);
        }
        // A legacy record cannot establish the original grant position. This is the
        // actual full-state observation before a NEW activation, never historical B2.
        return new(owner, new(options.PartitionId, version), null,
            Array.AsReadOnly(actual.Select(MaterializeTicket).ToArray()));
    }

    async ValueTask<DurableResourceLeaseConfirmation?> IDurableResourceLeaseOwnershipStore.ConfirmOwnershipAsync(
        DurableResourceLeaseOwner owner, long expectedWorkflowVersion, IReadOnlyList<ResourcePoolTicket> expectedTickets,
        CancellationToken cancellationToken)
    {
        if (workflows is null) throw new InvalidOperationException("Active lease confirmation requires the workflow event store.");
        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            var checkpoint = await workflows.LoadCheckpointAsync(owner.InstanceId, cancellationToken).ConfigureAwait(false);
            if (!checkpoint.HasValue || checkpoint.Value.StreamVersion.Value != expectedWorkflowVersion ||
                checkpoint.Value.ContentType != DurableExecutionEnvelopeV2.ContentType ||
                DurableScopedReservationRecovery.IsTerminal(checkpoint.Value) ||
                checkpoint.Value.Status == WorkflowInstanceStatus.CancellationRequested) return null;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload);
            var obligation = envelope.OwnedObligations.SingleOrDefault(o => o.Kind == DurableOwnedObligationKind.Resource &&
                o.ProtectionToken == owner.ProtectionToken && Owner(envelope, o) == owner);
            if (obligation?.LeasePhase is not ("Held" or "ReviewMarked" or "AmbiguousHeld") ||
                !envelope.Fibers.Any(f => f.FiberId == owner.FiberOccurrence && f.OwningScopeId == obligation.ScopeId &&
                    f.Phase is not (DurableFiberPhase.Completed or DurableFiberPhase.Failed or DurableFiberPhase.Cancelled))) return null;
            var journalled = checkpoint.Value.RuntimeState.ActiveResourceTickets.Where(t =>
                t.HolderInstanceId.Equals(owner.InstanceId) && t.HolderKey == owner.HolderKey).ToArray();
            var held = TicketsFor(state, owner.InstanceId, owner.HolderKey);
            if (!SameTicketValues(journalled, expectedTickets) || !ExactTickets(held, journalled) ||
                held.Any(t => !TicketOwnerMatches(t, owner)) || !ExactRequirements(obligation.LeaseRequirements, held)) return null;
            var origin = state.ReservationProvenance.SingleOrDefault(p => p.ProtectionToken == owner.ProtectionToken);
            if (origin is not null && (ProofOwner(origin) != owner || origin.WorkflowVersion >= expectedWorkflowVersion || !ExactTickets(origin.Tickets, journalled)))
                throw new InvalidOperationException("Active ownership conflicts with original reservation provenance.");
            var prior = state.OwnershipConfirmations.SingleOrDefault(p => p.ProtectionToken == owner.ProtectionToken);
            if (prior is not null)
            {
                if (ProofOwner(prior) != owner || prior.WorkflowVersion > expectedWorkflowVersion || !ExactTickets(prior.Tickets, journalled))
                    throw new InvalidOperationException("Active ownership confirmation conflicts with its occurrence.");
                // G1/W1/G2/W2 brackets one coherent current read; do not return an old
                // receipt on the strength of an unfenced later checkpoint observation.
                var currentG = await store.LoadLatestAsync(options.PartitionId, cancellationToken).ConfigureAwait(false);
                if (!options.PartitionId.Equals(currentG.PartitionId))
                    throw new InvalidOperationException("Confirmation replay returned the wrong governance partition.");
                if (currentG.Version != version) continue;
                var currentW = await workflows.LoadCheckpointAsync(owner.InstanceId, cancellationToken).ConfigureAwait(false);
                if (!currentW.HasValue || currentW.Value.StreamVersion.Value != expectedWorkflowVersion) return null;
                return new(MaterializeProof(prior), false);
            }
            var proof = NewProof(owner, expectedWorkflowVersion, version + 1, obligation.LeaseRequirements, held);
            var confirmed = state with { OwnershipConfirmations = [.. state.OwnershipConfirmations, proof] };
            if (await TryAppendAsync(version, "active-ownership-confirmed", confirmed, cancellationToken,
                    new Dictionary<InstanceId, long> { [owner.InstanceId] = expectedWorkflowVersion }).ConfigureAwait(false))
                return new(MaterializeProof(proof), true);
        }
        throw SerializationFailure("active ownership confirmation");
    }

    private DurableResourceLeaseProof MaterializeProof(LeaseProofDocument proof) =>
        new(ProofOwner(proof), new(options.PartitionId, proof.GovernanceVersion), proof.WorkflowVersion,
            Array.AsReadOnly(proof.Tickets.Select(MaterializeTicket).ToArray()));

    private static DurableResourceLeaseOwner Owner(DurableExecutionEnvelopeV2 envelope, DurableOwnedObligationState obligation) =>
        new(envelope.InstanceId, checked((int)envelope.ContinueAsNewGeneration), obligation.ObligationId,
            obligation.FiberId, obligation.ScopeId ?? "root", obligation.HolderKey!, obligation.ProtectionToken!);
    private static DurableResourceLeaseOwner ProofOwner(LeaseProofDocument proof) =>
        new(InstanceId.Parse(proof.InstanceId), proof.Generation, proof.ObligationId, proof.FiberOccurrence,
            proof.ScopeOccurrence, proof.HolderKey, proof.ProtectionToken);
    private static LeaseProofDocument NewProof(DurableResourceLeaseOwner owner, long workflowVersion, long governanceVersion,
        IReadOnlyList<ResourcePoolRequirement> requirements, TicketDocument[] tickets) =>
        new(owner.InstanceId.ToString(), owner.Generation, owner.ObligationId, owner.FiberOccurrence, owner.ScopeOccurrence,
            owner.HolderKey, owner.ProtectionToken, workflowVersion, governanceVersion,
            requirements.OrderBy(r => r.PoolName, StringComparer.Ordinal).Select(r => new RequirementDocument(r.PoolName, r.Count)).ToArray(),
            tickets.OrderBy(t => t.PoolName, StringComparer.Ordinal).ToArray());
    private static bool ProofHolderMatches(LeaseProofDocument proof, InstanceId instanceId, string holderKey) =>
        proof.InstanceId == instanceId.ToString() && proof.HolderKey == holderKey;
    private static bool TicketOwnerMatches(TicketDocument ticket, DurableResourceLeaseOwner owner) =>
        ticket.InstanceId == owner.InstanceId.ToString() && ticket.HolderKey == owner.HolderKey &&
        ticket.FiberOccurrence == owner.FiberOccurrence && (ticket.ScopeOccurrence ?? "root") == owner.ScopeOccurrence &&
        ticket.ProtectionToken == owner.ProtectionToken;
    private static bool SameTicketIdentity(ResourcePoolTicket a, ResourcePoolTicket b) =>
        a.TicketId == b.TicketId && a.PoolName == b.PoolName && a.Count == b.Count &&
        a.ProviderGeneration == b.ProviderGeneration && a.HolderInstanceId.Equals(b.HolderInstanceId) &&
        a.HolderKey == b.HolderKey && a.FiberId == b.FiberId && a.ScopeId == b.ScopeId &&
        a.AcquiredAt == b.AcquiredAt && a.ExpiresAt == b.ExpiresAt && a.ReviewDeadline == b.ReviewDeadline;
    private static bool SameTicketValues(IReadOnlyList<ResourcePoolTicket> left, IReadOnlyList<ResourcePoolTicket> right) =>
        left.Count != 0 && left.Count == right.Count && left.Select(t => t.TicketId).Distinct().Count() == left.Count &&
        right.Select(t => t.TicketId).Distinct().Count() == right.Count &&
        left.All(t => right.Any(r => SameTicketIdentity(t, r)));
    private static bool ExactTickets(TicketDocument[] actual, IReadOnlyList<ResourcePoolTicket> expected) =>
        SameTicketValues(actual.Select(MaterializeTicket).ToArray(), expected);
    private static bool ExactRequirements(IReadOnlyList<ResourcePoolRequirement> requirements, TicketDocument[] tickets) =>
        requirements.Count != 0 && requirements.Count == tickets.Length &&
        requirements.Select(r => r.PoolName).Distinct(StringComparer.Ordinal).Count() == requirements.Count &&
        tickets.Select(t => t.PoolName).Distinct(StringComparer.Ordinal).Count() == tickets.Length &&
        requirements.All(r => tickets.Any(t => t.PoolName == r.PoolName && t.Units == r.Count));

    private static void ValidateOwnershipProofs(GovernanceDocument state)
    {
        foreach (var proofs in new[] { state.ReservationProvenance, state.OwnershipConfirmations })
        {
            if (proofs.Contains(null) || proofs.Select(p => p.ProtectionToken).Distinct(StringComparer.Ordinal).Count() != proofs.Length)
                throw new InvalidOperationException("Duplicate or null lease ownership proof.");
            foreach (var proof in proofs)
            {
                if (!Guid.TryParse(proof.InstanceId, out var id) || id == Guid.Empty || proof.Generation < 0 ||
                    string.IsNullOrWhiteSpace(proof.ObligationId) || string.IsNullOrWhiteSpace(proof.FiberOccurrence) ||
                    string.IsNullOrWhiteSpace(proof.ScopeOccurrence) || string.IsNullOrWhiteSpace(proof.HolderKey) ||
                    !LeaseProtectionToken.TryParse(proof.ProtectionToken, out _) || proof.WorkflowVersion <= 0 || proof.GovernanceVersion <= 0 ||
                    proof.Requirements is null || proof.Tickets is null || proof.Tickets.Contains(null) || proof.Requirements.Contains(null) ||
                    !ExactRequirements(proof.Requirements.Select(r => new ResourcePoolRequirement(r.PoolName, r.Units)).ToArray(), proof.Tickets) ||
                    proof.Tickets.Any(t => !Guid.TryParseExact(t.TicketId, "N", out var ticketId) || ticketId == Guid.Empty ||
                        t.Units <= 0 || t.ProviderGeneration <= 0 || string.IsNullOrWhiteSpace(t.PoolName) ||
                        !state.Pools.Any(p => p.Name == t.PoolName && p.NextProviderGeneration >= t.ProviderGeneration) ||
                        !TicketOwnerMatches(t, ProofOwner(proof))) ||
                    proof.Tickets.Select(t => t.TicketId).Distinct(StringComparer.Ordinal).Count() != proof.Tickets.Length)
                    throw new InvalidOperationException("Malformed lease ownership proof.");
            }
        }
        foreach (var confirmation in state.OwnershipConfirmations)
        {
            var origin = state.ReservationProvenance.SingleOrDefault(p => p.ProtectionToken == confirmation.ProtectionToken);
            if (origin is not null && (ProofOwner(origin) != ProofOwner(confirmation) ||
                origin.WorkflowVersion >= confirmation.WorkflowVersion || origin.GovernanceVersion >= confirmation.GovernanceVersion ||
                !ExactTickets(origin.Tickets, confirmation.Tickets.Select(MaterializeTicket).ToArray())))
                throw new InvalidOperationException("Confirmation conflicts with reservation provenance.");
        }
    }
    private static void ValidateProofPositions(GovernanceDocument state, long version)
    {
        if (state.ReservationProvenance.Concat(state.OwnershipConfirmations).Any(p => p.GovernanceVersion > version))
            throw new InvalidOperationException("Lease ownership proof names an uncommitted governance position.");
    }
    private sealed record ScopedRequestRead(ResourcePoolAcquireRequest Request, DurableResourceLeaseOwner Owner, long Version);
    private sealed record LeaseProofDocument(string InstanceId, int Generation, string ObligationId, string FiberOccurrence,
        string ScopeOccurrence, string HolderKey, string ProtectionToken, long WorkflowVersion, long GovernanceVersion,
        RequirementDocument[] Requirements, TicketDocument[] Tickets);
}
