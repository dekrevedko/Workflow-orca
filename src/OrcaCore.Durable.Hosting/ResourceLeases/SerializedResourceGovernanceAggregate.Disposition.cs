using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Hosting.ResourceLeases;

internal sealed partial class SerializedResourceGovernanceAggregate
{
    // The original provider grant survives removal of the live ownership record.
    // A detached token is its own stable request coordinate, independent of a
    // caller's candidate confirmation ID until the accepting append commits.
    private sealed record DispositionReceipt(string Partition, Guid OriginalStore, long WorkflowVersion,
        long HeadVersion, string InstanceId, int Generation, string ObligationId, string FiberOccurrence,
        string ScopeOccurrence, string Token, string Purpose, DurableLeaseSettlement? Intent);

    private DispositionReceipt Receipt(LeaseProofDocument grant, long checkpoint, long head,
        string purpose, DurableLeaseSettlement? intent = null) =>
        new(options.PartitionId.Value, grant.Store, checkpoint, head, grant.InstanceId, grant.Generation,
            grant.ObligationId, grant.FiberOccurrence, grant.ScopeOccurrence, grant.ProtectionToken, purpose, intent);

    // The serialized aggregate owns the FIFO order. Only the prefix fitting the
    // post-release capacity can possibly be promoted. A change to any of these
    // facts loses the aggregate compare-and-append and forces fresh discovery.
    private Task<AdmissionRead> ReadCloseAdmissionsAsync(GovernanceDocument state, TicketDocument[] released,
        CancellationToken token)
    {
        if (state.Waiters.Length == 0) return Task.FromResult(new AdmissionRead([], [], workflows is not null));
        var free = state.Pools.ToDictionary(p => p.Name, p => p.CurrentCapacity, StringComparer.Ordinal);
        foreach (var ticket in state.Tickets) free[ticket.PoolName] -= ticket.Units;
        foreach (var ticket in released) free[ticket.PoolName] += ticket.Units;
        var prefix = 0;
        foreach (var waiter in state.Waiters)
        {
            if (waiter.Requirements.Any(r => free[r.PoolName] < r.Units)) break;
            foreach (var requirement in waiter.Requirements) free[requirement.PoolName] -= requirement.Units;
            prefix++;
        }
        return ReadAdmissionsAsync(state.Waiters.Take(prefix).Where(w => w.ProtectionToken is not null)
            .Select(w => (InstanceId.Parse(w.InstanceId), w.HolderKey, w.ProtectionToken)), token);
    }

    private static LeaseProofDocument? OriginalGrant(GovernanceDocument state, string? token) =>
        state.ReservationProvenance.SingleOrDefault(p => p.ProtectionToken == token) ??
        state.OwnershipConfirmations.SingleOrDefault(p => p.ProtectionToken == token);

    // The independently established grant moves with the ticket group on
    // release. A restored host must compare to that persisted origin, never to
    // its current incarnation or to an unchecked value on the disposition.
    private static bool MatchesOriginal(GovernanceDocument state, ReleaseEvidenceDocument evidence, DispositionReceipt receipt) =>
        evidence.OriginalGrant is { } grant && grant.Store != Guid.Empty && grant.Store == receipt.OriginalStore &&
        grant.InstanceId == receipt.InstanceId && grant.HolderKey == evidence.HolderKey &&
        grant.Generation == receipt.Generation && grant.ObligationId == receipt.ObligationId &&
        grant.FiberOccurrence == receipt.FiberOccurrence && grant.ScopeOccurrence == receipt.ScopeOccurrence &&
        grant.ProtectionToken == receipt.Token && grant.WorkflowVersion <= receipt.WorkflowVersion &&
        grant.GovernanceVersion > 0 && grant.WorkflowVersion > 0 && grant.Requirements is not null &&
        grant.Tickets is not null && !grant.Requirements.Contains(null) && !grant.Tickets.Contains(null) &&
        Guid.TryParse(grant.InstanceId, out var id) && id != Guid.Empty &&
        ExactRequirements(grant.Requirements.Select(r => new ResourcePoolRequirement(r.PoolName, r.Units)).ToArray(),
            grant.Tickets) &&
        grant.Tickets.All(t => TicketOwnerMatches(t, ProofOwner(grant)) && t.Units > 0 && t.ProviderGeneration > 0 &&
            state.Pools.Any(p => p.Name == t.PoolName && p.NextProviderGeneration >= t.ProviderGeneration)) &&
        evidence.ReleasedTickets.All(t => TicketOwnerMatches(t, ProofOwner(grant))) &&
        !state.Tickets.Any(t => t.ProtectionToken == grant.ProtectionToken ||
            t.InstanceId == grant.InstanceId && t.HolderKey == grant.HolderKey ||
            grant.Tickets.Any(original => original.TicketId == t.TicketId)) &&
        ExactTickets(grant.Tickets, evidence.ReleasedTickets.Select(MaterializeTicket).ToArray());

    private static string ReceiptIdentity(ReleaseEvidenceDocument evidence) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(evidence)));

    private async ValueTask<bool> IsRecordedConfirmationAsync(GovernanceDocument state,
        ReleaseEvidenceDocument evidence, CancellationToken token)
    {
        if (evidence.Disposition is not { Purpose: "Confirm", Intent: null } proof ||
            proof.Partition != options.PartitionId.Value || !MatchesOriginal(state, evidence, proof) ||
            proof.Token != evidence.ProtectionToken || proof.InstanceId != evidence.InstanceId ||
            proof.WorkflowVersion <= 0 || proof.HeadVersion < proof.WorkflowVersion ||
            proof.Generation < 0 || string.IsNullOrWhiteSpace(proof.ObligationId) ||
            evidence.ReleasedTickets.Length == 0 || evidence.ReleasedTickets.Any(ticket =>
                ticket.FiberOccurrence != proof.FiberOccurrence ||
                (ticket.ScopeOccurrence ?? "root") != proof.ScopeOccurrence)) return false;
        if (!state.ConfirmationBindings.Any(binding =>
                binding.ProtectionToken == proof.Token && binding.ConfirmationId == evidence.ConfirmationId) ||
            (authorityPort ?? workflows as IInstanceAuthorityStore) is not { } authority) return false;
        var identity = ReceiptIdentity(evidence);
        return await authority.UpdateAuthorityAsync(Guid.Parse(proof.InstanceId), (row, _) =>
            row.DispositionReceipts.GetValueOrDefault(proof.Token) == identity, token).ConfigureAwait(false);
    }

    private readonly record struct DetachedGrant(DispositionReceipt Receipt, ProtectedPosition Position);

    private async Task<(bool Retry, DetachedGrant? Match)> ReadDetachedAsync(GovernanceDocument state,
        ResourcePoolStopConfirmationRequest request, CancellationToken token)
    {
        if (workflows is null) return default;
        var saved = await workflows.LoadCheckpointAsync(request.HolderInstanceId, token).ConfigureAwait(false);
        if (!saved.HasValue || saved.Value.ContentType != DurableExecutionEnvelopeV2.ContentType) return default;
        var checkpoint = saved.Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var lease = envelope.OwnedObligations.SingleOrDefault(o => o.Kind == DurableOwnedObligationKind.Resource &&
            o.ProtectionToken == request.ProtectionToken.Value && o.HolderKey == request.HolderKey);
        if (lease is not { LeasePhase: "Quarantined" } || !envelope.InstanceId.Equals(request.HolderInstanceId)) return default;
        var position = ProtectedPosition.From(checkpoint);
        if ((authorityPort ?? workflows as IInstanceAuthorityStore) is { } authority)
        {
            var (head, pending) = await authority.UpdateAuthorityAsync(request.HolderInstanceId.Value,
                (row, _) => (row.ProtectedHead, row.EvidenceCheckAt is not null), token).ConfigureAwait(false);
            // Parent progress can carry a quarantined child across checkpoints.
            // Restart the whole decision, including the confirmation binding and
            // governance snapshot. A same-version digest mismatch is still invalid.
            if (head?.Version > position.Version) return (true, null);
            if (pending || head != position) return default;
        }
        var original = await DurableLeaseGrantAuthority.ResolveAsync(workflows, request.HolderInstanceId,
            checkpoint.StreamVersion, envelope, lease, checkpoint.RuntimeState.ActiveResourceTickets, token)
            .ConfigureAwait(false);
        var grant = ExactOriginal(state, envelope, lease, original);
        if (grant is null) return default;
        var tail = await workflows.LoadTailAsync(new(request.HolderInstanceId), checkpoint.StreamVersion, token)
            .ConfigureAwait(false);
        var receipt = Receipt(grant, position.Version, checked(position.Version + tail.Count), "Confirm");
        return (false, new DetachedGrant(receipt, position));
    }

    private static LeaseProofDocument? ExactOriginal(GovernanceDocument state, DurableExecutionEnvelopeV2 envelope,
        DurableOwnedObligationState lease, IReadOnlyList<ResourcePoolTicket> original)
    {
        var proof = OriginalGrant(state, lease.ProtectionToken);
        var owner = Owner(envelope, lease);
        var tickets = TicketsFor(state, owner.InstanceId, owner.HolderKey);
        if (proof is null || proof.Store == Guid.Empty || ProofOwner(proof) != owner || !ExactTickets(proof.Tickets, original) ||
            !ExactTickets(tickets, original) || !ExactRequirements(lease.LeaseRequirements, tickets) ||
            tickets.Any(ticket => !TicketOwnerMatches(ticket, owner))) return null;
        return proof;
    }

    async Task<Option<ResourcePoolReleaseEvidence>> IProtectedLeaseCloser.CloseProtectedLeaseAsync(
        ExecutionGrant grant, DurableOwnedObligationState obligation, IReadOnlyList<ResourcePoolTicket> original,
        StreamVersion expectedVersion, DateTimeOffset now, CancellationToken token)
    {
        if (workflows is null || obligation.Settlement is not { Purpose: "Close" } intent) return default;
        await EnsureInitializedAsync(token).ConfigureAwait(false);
        var instance = InstanceId.Parse(grant.Instance.ToString());
        var saved = await workflows.LoadCheckpointAsync(instance, token).ConfigureAwait(false);
        if (!saved.HasValue || saved.Value.ContentType != DurableExecutionEnvelopeV2.ContentType) return default;
        var checkpoint = saved.Value;
        if (checkpoint.StreamVersion.Value > expectedVersion.Value) return default;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var lease = envelope.OwnedObligations.SingleOrDefault(o => o.Kind == DurableOwnedObligationKind.Resource &&
            o.ObligationId == obligation.ObligationId);
        if (lease is not { LeasePhase: "Held" or "ReviewMarked" } || lease.Settlement != intent ||
            !envelope.InstanceId.Equals(instance) || Owner(envelope, lease) != Owner(envelope, obligation) ||
            envelope.ContinueAsNewGeneration != intent.Generation ||
            !DurableLeaseGrantAuthority.IsCompleteGroup(instance, lease, original) ||
            !SameTicketValues(checkpoint.RuntimeState.ActiveResourceTickets.Where(t => t.HolderKey == lease.HolderKey)
                .ToArray(), original)) return default;

        var position = ProtectedPosition.From(checkpoint);
        // A concurrent sibling or a different workflow may advance the shared
        // partition. Retry those conflicts within the caller's bounded budget.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var (version, state) = await LoadStateAsync(token).ConfigureAwait(false);
            var prior = state.ReleaseEvidence.SingleOrDefault(e => e.ProtectionToken == lease.ProtectionToken);
            if (prior is not null)
            {
                if (prior.Disposition is not { Purpose: "Close" } binding || binding.Intent != intent ||
                    binding.Partition != options.PartitionId.Value || binding.Token != lease.ProtectionToken ||
                    binding.ObligationId != lease.ObligationId || !MatchesOriginal(state, prior, binding) ||
                    binding.InstanceId != instance.ToString() || binding.Generation != intent.Generation ||
                    binding.FiberOccurrence != lease.FiberId || binding.ScopeOccurrence != (lease.ScopeId ?? "root") ||
                    binding.HeadVersion > expectedVersion.Value || binding.WorkflowVersion <= intent.Position ||
                    prior.ConfirmationId is not null || prior.HolderKey != lease.HolderKey ||
                    prior.InstanceId != instance.ToString() ||
                    !ExactTickets(prior.ReleasedTickets, original) ||
                    TicketsFor(state, instance, lease.HolderKey!).Length != 0) return default;
                var identity = ReceiptIdentity(prior);
                if ((authorityPort ?? workflows as IInstanceAuthorityStore) is not { } authority ||
                    !await authority.UpdateAuthorityAsync(grant.Instance, (row, time) =>
                        row.Owns(grant, time) && row.Current == grant &&
                        row.ProtectedHead == position && row.EvidenceCheckAt is null &&
                        row.DispositionReceipts.GetValueOrDefault(binding.Token) == identity &&
                        row.Settlements.TryGetValue(intent.IntentId, out var duty) &&
                        duty.Store != Guid.Empty && duty.Store == intent.Store, token).ConfigureAwait(false))
                    return default;
                return Option<ResourcePoolReleaseEvidence>.Some(MaterializeEvidence(prior));
            }
            var proof = ExactOriginal(state, envelope, lease, original);
            if (proof is null) return default;
            var disposition = Receipt(proof, checkpoint.StreamVersion.Value, expectedVersion.Value, "Close", intent);
            var admissions = await ReadCloseAdmissionsAsync(state, proof.Tickets, token).ConfigureAwait(false);
            var (next, _, promoted) = ReleaseHolder(state, instance, lease.HolderKey!, now, null,
                admissions, version + 1, lease.ProtectionToken, disposition);
            if (!await AppendDispositionAsync(version, "holder-released", next, admissions.ForPromotions(promoted),
                    disposition, position, grant, token).ConfigureAwait(false)) continue;
            QueuePromotions(admissions, promoted);
            return Option<ResourcePoolReleaseEvidence>.Some(MaterializeEvidence(
                next.ReleaseEvidence.Single(e => e.ProtectionToken == lease.ProtectionToken)));
        }
        return default;
    }

    private async Task<bool> AppendDispositionAsync(long version, string operation, GovernanceDocument next,
        Dictionary<InstanceId, long> checkpoints, DispositionReceipt disposition, ProtectedPosition position,
        ExecutionGrant? grant, CancellationToken token)
    {
        var instance = InstanceId.Parse(disposition.InstanceId);
        if (checkpoints.TryGetValue(instance, out var current) && current != disposition.WorkflowVersion) return false;
        checkpoints[instance] = disposition.WorkflowVersion;
        var previousGrant = GovernanceFence.Owner.Value;
        var previousClose = GovernanceFence.Disposition.Value;
        try
        {
            GovernanceFence.Owner.Value = grant;
            GovernanceFence.Disposition.Value = new(instance.Value, disposition.Intent?.IntentId, disposition.Intent?.Store,
                disposition.Purpose == "Confirm" ? disposition.Token : null, disposition.HeadVersion, position,
                disposition.Token, ReceiptIdentity(next.ReleaseEvidence.Single(e => e.ProtectionToken == disposition.Token)));
            return await TryAppendAsync(version, operation, next, token, checkpoints).ConfigureAwait(false);
        }
        finally
        {
            GovernanceFence.Owner.Value = previousGrant;
            GovernanceFence.Disposition.Value = previousClose;
        }
    }
}
