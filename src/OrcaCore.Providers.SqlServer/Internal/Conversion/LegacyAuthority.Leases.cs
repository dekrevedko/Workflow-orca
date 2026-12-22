using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.Conversion.LegacyDocuments;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyAuthority
{
    private sealed record LeaseAnchor(InstanceAuthority Row, CheckpointWrite Checkpoint, long Generation,
        DurableOwnedObligationState Lease);

    private static void CheckLeases(Dictionary<string, GovernanceDocument> partitions,
        Dictionary<Guid, InstanceAuthority> rows, Dictionary<(Guid, string), LeaseAnchor> leases, StateSnapshot workflow)
    {
        foreach (var (partition, state) in partitions)
        {
            foreach (var (instance, token) in state.Tickets.Select(t => (t.InstanceId, t.ProtectionToken))
                .Concat(state.Waiters.Select(w => (w.InstanceId, w.ProtectionToken))))
            {
                var id = Guid.Parse(instance);
                Require(rows.GetValueOrDefault(id)?.Purged != true &&
                    (token is null || leases.TryGetValue((id, token), out var owner) && owner.Row.Partition == partition),
                    "orphaned reservation");
            }
            foreach (var proof in state.ReservationProvenance.Concat(state.OwnershipConfirmations))
                Require(leases.TryGetValue((Guid.Parse(proof.InstanceId), proof.ProtectionToken), out var owner) &&
                    owner.Row.Partition == partition && Matches(owner, proof) &&
                    SameTickets(proof.Tickets, state.Tickets.Where(t => t.ProtectionToken == proof.ProtectionToken).ToArray()),
                    "outstanding reservation provenance");
        }

        foreach (var ((id, token), anchor) in leases)
        {
            var lease = anchor.Lease;
            var state = anchor.Row.Partition is { } key ? partitions.GetValueOrDefault(key) : null;
            var pending = lease.LeasePhase is "Queued" or "PendingCommit";
            var live = lease.LeasePhase is "Held" or "ReviewMarked" or "AmbiguousHeld" or "Quarantined";
            Require(live || pending || lease.LeasePhase is "Released" or "CancelledBeforeGrant" or "LeaseLost",
                "protected lease phase");
            var tickets = state?.Tickets.Where(t => t.ProtectionToken == token).ToArray() ?? [];
            var waiter = state?.Waiters.SingleOrDefault(w => w.ProtectionToken == token);
            var evidence = state?.ReleaseEvidence.SingleOrDefault(e => e.ProtectionToken == token);
            var active = anchor.Checkpoint.RuntimeState.ActiveResourceTickets.Where(t => t.HolderKey == lease.HolderKey).ToArray();
            if (waiter is not null)
                Require(pending && tickets.Length == 0 && evidence is null &&
                    waiter.HolderKey == lease.HolderKey && waiter.FiberOccurrence == lease.FiberId &&
                    waiter.ScopeOccurrence == lease.ScopeId && RequirementsMatch(lease, waiter.Requirements), "protected waiter");
            if (anchor.Row.DispositionReceipts.ContainsKey(token))
            {
                Require(evidence?.OriginalGrant is { } grant && Matches(anchor, grant) &&
                    SameTickets(grant.Tickets, evidence.ReleasedTickets) && tickets.Length == 0 &&
                    evidence.Disposition is { } proof && (proof.GetProperty("Purpose").GetString() switch
                    {
                        "Confirm" => lease.LeasePhase == "Quarantined" && anchor.Row.PendingConfirmations.Contains(token) ||
                            lease.LeasePhase == "Released" && lease.AcceptedConfirmationId == evidence.ConfirmationId,
                        "Close" => lease.LeasePhase == "Released" ||
                            lease.LeasePhase is "Held" or "ReviewMarked" && lease.Settlement is not null &&
                            proof.GetProperty("Intent").Deserialize<DurableLeaseSettlement>() == lease.Settlement,
                        _ => false
                    }), "checkpoint disposition");
                tickets = evidence.ReleasedTickets;
            }
            else if (tickets.Length != 0 || live)
            {
                Require(state is not null && (live || pending) && evidence is null && tickets.Length > 0 &&
                    state.ReservationProvenance.Concat(state.OwnershipConfirmations).Any(p => p.ProtectionToken == token),
                    "missing protected ticket group");
            }
            else if (pending && evidence is not null)
            {
                // A stopped reservation can be closed before adoption. The
                // workflow may not yet have acknowledged the cancellation.
                Require(Guid.Parse(evidence.InstanceId) == id && evidence.HolderKey == lease.HolderKey &&
                    evidence.ConfirmationId is null && evidence.Disposition is null, "reservation closure");
                tickets = evidence.ReleasedTickets;
                if (tickets.Length == 0 && active.Length == 0 && lease.LeaseTickets.Count == 0) continue;
            }
            else
            {
                Require(!pending || active.Length == 0 && lease.LeaseTickets.Count == 0 &&
                    (lease.LeasePhase == "Queued" || waiter is not null),
                    "missing reservation outcome");
                continue;
            }
            Require(RequirementsMatch(lease, tickets.Select(t => new RequirementDocument(t.PoolName, t.Units)).ToArray()) &&
                tickets.All(t => Guid.Parse(t.InstanceId) == id && t.HolderKey == lease.HolderKey &&
                    t.FiberOccurrence == lease.FiberId && t.ScopeOccurrence == lease.ScopeId && t.ProtectionToken == token),
                "lease ticket owner");
            if (lease.LeasePhase == "Quarantined" && active.Length == 0)
                active = DetachedGrant(workflow, anchor);
            if (live || active.Length > 0)
                Require(SameTickets(tickets, active.Select(t => new TicketDocument(t.TicketId.ToString("N"), t.PoolName, t.Count,
                    t.HolderInstanceId.ToString(), t.HolderKey, t.AcquiredAt, t.ExpiresAt, t.FiberId?.Value, t.ScopeId?.Value,
                    t.ProviderGeneration, t.ReviewDeadline, t.ReviewMarked, token)).ToArray()), "workflow ticket group");
            Require(lease.LeaseTickets.Select(t => t.TicketId).Distinct().Count() == lease.LeaseTickets.Count &&
                lease.LeaseTickets.All(cached => tickets.Any(t => t.TicketId == cached.TicketId &&
                    t.PoolName == cached.PoolName && t.Units == cached.Units &&
                    t.ProviderGeneration == cached.ProviderGeneration && t.ReviewDeadline == cached.ReviewDeadline)),
                "conflicting lease ticket cache");
        }
    }

    private static ResourcePoolTicket[] DetachedGrant(StateSnapshot workflow, LeaseAnchor anchor)
    {
        // A terminal quarantine detaches the tickets from active runtime state.
        // The lexical cache may be partial. Resolve membership from the one
        // acquisition in the checkpoint's own generation, just as recovery does.
        var events = workflow.Streams.Single(s => s.InstanceId.Value == anchor.Row.Instance).Events;
        var head = anchor.Checkpoint.StreamVersion.Value;
        Require(head > 0 && head <= events.Count, "missing detached grant stream");
        long generation = 0;
        WorkflowResourcePoolAcquiredEvent? grant = null;
        for (var i = 0; i < head; i++)
        {
            var fact = events[i].Restore();
            Require(fact.InstanceId.Value == anchor.Row.Instance && (i == 0) == (fact is WorkflowStartedEvent),
                "detached grant history");
            if (fact is WorkflowContinuedAsNewEvent next)
            {
                Require(next.Generation == generation + 1, "detached grant generation");
                generation = next.Generation;
            }
            if (generation != anchor.Generation || fact is not WorkflowResourcePoolAcquiredEvent acquired ||
                acquired.HolderKey != anchor.Lease.HolderKey) continue;
            Require(grant is null && acquired.FiberId?.Value == anchor.Lease.FiberId &&
                acquired.ScopeId?.Value == anchor.Lease.ScopeId, "ambiguous detached grant");
            grant = acquired;
        }
        Require(generation == anchor.Generation && grant is not null, "missing detached grant");
        return grant.Tickets.ToArray();
    }

    private static bool Matches(LeaseAnchor anchor, LeaseProofDocument proof) =>
        proof.Store != Guid.Empty && Guid.Parse(proof.InstanceId) == anchor.Row.Instance &&
        proof.Generation == anchor.Generation && proof.ObligationId == anchor.Lease.ObligationId &&
        proof.HolderKey == anchor.Lease.HolderKey && proof.ProtectionToken == anchor.Lease.ProtectionToken &&
        proof.FiberOccurrence == anchor.Lease.FiberId && proof.ScopeOccurrence == (anchor.Lease.ScopeId ?? "root") &&
        proof.WorkflowVersion > 0 && proof.WorkflowVersion <= anchor.Checkpoint.StreamVersion.Value &&
        RequirementsMatch(anchor.Lease, proof.Requirements);

    private static bool RequirementsMatch(DurableOwnedObligationState lease, RequirementDocument[] requirements) =>
        requirements.Length > 0 && requirements.Length == lease.LeaseRequirements.Count &&
        requirements.Select(r => r.PoolName).Distinct().Count() == requirements.Length &&
        requirements.All(r => r.Units > 0 && lease.LeaseRequirements.Any(q => q.PoolName == r.PoolName && q.Count == r.Units));
}
