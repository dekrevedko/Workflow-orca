using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using ProjectionWorkflowInstanceSnapshot = global::OrcaCore.Abstractions.Providers.WorkflowProjectionSnapshot;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed class DurableResourceLeaseDiagnostics(
    DurableCommandProcessor processor,
    IWorkflowProjectionStore projections,
    Func<InstanceId[], CancellationToken, Task<CheckpointWrite[]>>? batch = null)
{
    public async IAsyncEnumerable<DurableResourceLeaseObligationSnapshot> EnumerateOutstandingAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var materialized = new List<DurableResourceLeaseObligationSnapshot>();
        var duties = new List<(string State, DateTimeOffset? Since)>();
        var snapshots = await projections.ListLeaseRecoveryCandidatesAsync(cancellationToken).ConfigureAwait(false);
        var pools = await processor.ListResourcePoolsAsync(cancellationToken).ConfigureAwait(false);
        var ordered = snapshots.OrderBy(snapshot => snapshot.InstanceId.ToString(), StringComparer.Ordinal);
        await foreach (var (workflow, first) in LeaseCheckpointReader.ReadAsync(
                           processor.EventStore, ordered, batch, cancellationToken).ConfigureAwait(false))
        {
            var (checkpoint, envelope) = await ObserveAsync(workflow.InstanceId, first, processor.Runtime.Authority,
                processor.EventStore.LoadCheckpointAsync, duties, null, cancellationToken).ConfigureAwait(false);
            if (envelope is null) continue;
            foreach (var obligation in envelope.OwnedObligations
                         .Where(candidate =>
                             candidate.Kind == DurableOwnedObligationKind.Resource &&
                             candidate.ProtectionToken is not null &&
                             candidate.LeasePhase is not (
                                 nameof(DurableLeaseObligationPhase.Released) or
                                 nameof(DurableLeaseObligationPhase.CancelledBeforeGrant)))
                         .OrderBy(candidate => candidate.RegistrationSequence))
            {
                materialized.Add(await MaterializeAsync(workflow, checkpoint, envelope, obligation, pools,
                    cancellationToken).ConfigureAwait(false));
            }
        }

        ProtectedSettlementTelemetry.Refresh(processor.EventStore, duties,
            (processor.DeadlineClock ?? TimeProvider.System).GetUtcNow());
        OrcaCoreDurableDiagnostics.RefreshLeaseObligations(materialized);
        foreach (var snapshot in materialized)
        {
            yield return snapshot;
        }
    }

    public async ValueTask<DurableResourceLeaseObligationSnapshot?> GetAsync(
        LeaseProtectionToken protectionToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(protectionToken);
        var snapshots = await projections.ListLeaseRecoveryCandidatesAsync(cancellationToken).ConfigureAwait(false);
        var pools = await processor.ListResourcePoolsAsync(cancellationToken).ConfigureAwait(false);
        // The pool is only a search hint. A released or queued token can still
        // belong to any retained checkpoint, even if its owner holds no ticket.
        var holders = pools.SelectMany(pool => pool.HeldTickets)
            .Select(ticket => ticket.HolderInstanceId)
            .ToHashSet();
        foreach (var workflow in snapshots
                     .OrderByDescending(snapshot => holders.Contains(snapshot.InstanceId))
                     .ThenBy(snapshot => snapshot.InstanceId.ToString(), StringComparer.Ordinal))
        {
            var checkpoint = await processor.EventStore.LoadCheckpointAsync(
                workflow.InstanceId,
                cancellationToken).ConfigureAwait(false);
            if (!checkpoint.HasValue ||
                checkpoint.Value.ContentType != DurableExecutionEnvelopeV2.ContentType)
            {
                continue;
            }

            var (current, envelope) = await ObserveAsync(workflow.InstanceId, checkpoint.Value, processor.Runtime.Authority,
                processor.EventStore.LoadCheckpointAsync, null, protectionToken.Value, cancellationToken).ConfigureAwait(false);
            if (envelope is null) continue;
            var obligation = envelope.OwnedObligations.SingleOrDefault(candidate =>
                candidate.Kind == DurableOwnedObligationKind.Resource &&
                candidate.LeasePhase != nameof(DurableLeaseObligationPhase.CancelledBeforeGrant) &&
                string.Equals(candidate.ProtectionToken, protectionToken.Value, StringComparison.Ordinal));
            if (obligation is not null)
                return await MaterializeAsync(workflow, current, envelope, obligation, pools,
                    cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    // The checkpoint and its independently pinned position are separate reads.
    // A sibling can commit between them. Resample the pair without ever using
    // mismatched bytes, waiting indefinitely or counting the same duty twice.
    internal static async ValueTask<(CheckpointWrite Checkpoint, DurableExecutionEnvelopeV2? Envelope)> ObserveAsync(
        InstanceId instance, CheckpointWrite checkpoint, IInstanceAuthorityStore? authority,
        Func<InstanceId, CancellationToken, Task<Option<CheckpointWrite>>> reload,
        List<(string State, DateTimeOffset? Since)>? duties, string? token, CancellationToken cancellationToken)
    {
        const int maxReloads = 3;
        for (var attempt = 0; ; attempt++)
        {
            var envelope = DurableCommitMaterializer.ReadPosition(instance, checkpoint);
            if (token is not null && envelope?.OwnedObligations.Any(o => o.ProtectionToken == token) != true)
                return (checkpoint, null);
            if (authority is null) return (checkpoint, envelope);

            var observed = await authority.UpdateAuthorityAsync(instance.Value, (row, _) =>
            {
                var matches = row.ProtectedHead?.Matches(checkpoint) ??
                    !DurableCommitMaterializer.RequiresProtectedPosition(envelope);
                var trusted = row.EvidenceCheckAt is null && matches;
                var retry = !matches && row.EvidenceCheckAt is null && attempt < maxReloads;
                var metrics = duties is null ? null : ProtectedSettlementTelemetry.Observe(
                    row, trusted ? envelope : null, checkpoint.RuntimeState.ActiveResourceTickets);
                return (trusted, retry, metrics);
            }, cancellationToken).ConfigureAwait(false);
            if (observed.retry)
            {
                var next = await reload(instance, cancellationToken).ConfigureAwait(false);
                if (next.HasValue)
                {
                    checkpoint = next.Value;
                    continue;
                }
            }
            if (observed.metrics is not null) duties!.AddRange(observed.metrics);
            return (checkpoint, observed.trusted ? envelope : null);
        }
    }

    private async ValueTask<DurableResourceLeaseObligationSnapshot> MaterializeAsync(
        ProjectionWorkflowInstanceSnapshot workflow,
        CheckpointWrite checkpoint,
        DurableExecutionEnvelopeV2 envelope,
        DurableOwnedObligationState obligation,
        IReadOnlyList<ResourcePoolSnapshot> pools,
        CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<DurableResourceLeaseObligationStatus>(obligation.LeasePhase, out var status) ||
            !Enum.IsDefined(status) || !string.Equals(obligation.LeasePhase, status.ToString(), StringComparison.Ordinal))
            throw new InvalidOperationException("A resource lease diagnostic has an unsupported phase.");
        var providerTickets = pools
            .SelectMany(pool => pool.HeldTickets)
            .Where(ticket =>
                ticket.HolderInstanceId.Equals(workflow.InstanceId) &&
                string.Equals(ticket.HolderKey, obligation.HolderKey, StringComparison.Ordinal))
            .ToDictionary(ticket => ticket.TicketId.ToString("N"), StringComparer.Ordinal);
        IReadOnlyList<ResourcePoolTicket> original = [];
        ResourcePoolReleaseEvidence? receiptMarks = null;
        var owningWorkflow = checkpoint.InstanceId.Equals(workflow.InstanceId) && envelope.InstanceId.Equals(workflow.InstanceId);
        var quarantined = owningWorkflow && obligation.LeasePhase == nameof(DurableLeaseObligationPhase.Quarantined);
        if (owningWorkflow && obligation.LeasePhase is (nameof(DurableLeaseObligationPhase.Held) or
            nameof(DurableLeaseObligationPhase.ReviewMarked) or nameof(DurableLeaseObligationPhase.AmbiguousHeld)))
        {
            var active = checkpoint.RuntimeState.ActiveResourceTickets.Where(ticket =>
                ticket.HolderKey == obligation.HolderKey).ToArray();
            if (DurableLeaseGrantAuthority.IsCompleteGroup(workflow.InstanceId, obligation, active)) original = active;
        }
        else if (owningWorkflow && obligation.LeasePhase is (nameof(DurableLeaseObligationPhase.Queued) or
                 nameof(DurableLeaseObligationPhase.PendingCommit)))
        {
            var candidate = providerTickets.Values.ToArray();
            if (DurableLeaseGrantAuthority.IsCompleteGroup(workflow.InstanceId, obligation, candidate))
            {
                var owner = new DurableResourceLeaseOwner(workflow.InstanceId, checked((int)envelope.ContinueAsNewGeneration),
                    obligation.ObligationId, obligation.FiberId, obligation.ScopeId ?? "root", obligation.HolderKey!,
                    obligation.ProtectionToken!);
                // This is a separate current G observation, not an atomic W/G read or a historical B2 stamp.
                var proof = await processor.ReadLeaseReservationAsync(owner, candidate, checkpoint.StreamVersion.Value,
                    cancellationToken).ConfigureAwait(false);
                if (proof is not null && proof.Owner == owner &&
                    DurableLeaseGrantAuthority.IsCompleteGroup(workflow.InstanceId, obligation, proof.Tickets) &&
                    proof.Tickets.Count == candidate.Length && proof.Tickets.All(ticket => candidate.Any(sample =>
                        SameTicket(ticket, sample))))
                {
                    original = proof.Tickets;
                    status = DurableResourceLeaseObligationStatus.PendingCommit;
                }
            }
        }
        else if (quarantined)
        {
            var completeCache = HasCompleteDisplayGroup(obligation);
            var receipt = await processor.GetResourceReleaseEvidenceAsync(
                LeaseProtectionToken.Parse(obligation.ProtectionToken!), cancellationToken).ConfigureAwait(false);
            var usableReceipt = receipt.HasValue && receipt.Value.HolderInstanceId.Equals(workflow.InstanceId) &&
                receipt.Value.HolderKey == obligation.HolderKey && receipt.Value.ProtectionToken?.Value == obligation.ProtectionToken &&
                DurableLeaseGrantAuthority.IsCompleteGroup(workflow.InstanceId, obligation, receipt.Value.ReleasedTickets);
            if (!completeCache || usableReceipt || providerTickets.Values.Any(ticket => ticket.ReviewMarked))
            {
                original = await DurableLeaseGrantAuthority.ResolveAsync(processor.EventStore, workflow.InstanceId,
                    checkpoint.StreamVersion, envelope, obligation, checkpoint.RuntimeState.ActiveResourceTickets,
                    cancellationToken).ConfigureAwait(false);
                if (!completeCache && original.Count == 0)
                    throw new InvalidOperationException("A resource lease diagnostic has incomplete original grant evidence.");
                if (usableReceipt && original.Count > 0 && DurableResourceLeaseRecovery.CanCloseQuarantinedLease(
                    workflow.InstanceId, obligation, original, receipt.Value)) receiptMarks = receipt.Value;
            }
        }
        var display = original.Count == 0 ? obligation.LeaseTickets : DurableLeaseGrantAuthority.Retain(original)
            .Select(ticket => ticket with { ReviewMarked = ticket.ReviewMarked || obligation.LeaseTickets.Any(known =>
                known.ReviewMarked && SameDisplayTicket(known, ticket)) || receiptMarks?.ReleasedTickets.Any(known =>
                known.ReviewMarked && known.TicketId.ToString("N") == ticket.TicketId) == true }).ToArray();
        var tickets = display
            .OrderBy(ticket => ticket.PoolName, StringComparer.Ordinal)
            .ThenBy(ticket => ticket.ProviderGeneration)
            .Select(ticket =>
            {
                providerTickets.TryGetValue(ticket.TicketId, out var current);
                var independent = original.SingleOrDefault(row => row.TicketId.ToString("N") == ticket.TicketId);
                // Complete legacy display facts without independent evidence retain only their known marks.
                if (quarantined && independent is null) current = null;
                if (current is not null && independent is not null && !SameTicket(independent, current)) current = null;
                return new DurableResourceLeaseTicketSnapshot(
                    ticket.TicketId,
                    ResourcePoolName.Create(ticket.PoolName),
                    ticket.Units,
                    ticket.ProviderGeneration,
                    ticket.ReviewDeadline ?? DateTimeOffset.MaxValue,
                    ticket.ReviewMarked || current?.ReviewMarked == true);
            })
            .ToArray();
        // Governance can review a ticket while its workflow is cold. Promote
        // only a live, verified grant, never a pending or quarantined owner.
        if (status == DurableResourceLeaseObligationStatus.Held &&
            original.Count != 0 && tickets.Any(ticket => ticket.ReviewMarked))
            status = DurableResourceLeaseObligationStatus.ReviewMarked;
        return new DurableResourceLeaseObligationSnapshot(
            obligation.ObligationId,
            workflow.InstanceId,
            envelope.PlanBinding.DefinitionId,
            envelope.PlanBinding.DefinitionVersion,
            checked((int)envelope.ContinueAsNewGeneration),
            obligation.FiberId,
            obligation.ScopeId ?? "root",
            FailureProvenance.LocationFromCompilerPath(obligation.AuthoredPath),
            LeaseProtectionToken.Parse(obligation.ProtectionToken!),
            status,
            tickets,
            status == DurableResourceLeaseObligationStatus.Quarantined
                ? obligation.LeaseQuarantinedAt
                : null,
            obligation.AcceptedConfirmationId is null
                ? null
                : StopConfirmationId.Create(obligation.AcceptedConfirmationId));
    }

    private static bool SameTicket(ResourcePoolTicket expected, ResourcePoolTicket actual) =>
        (expected with { ReviewMarked = false }) == (actual with { ReviewMarked = false });

    private static bool SameDisplayTicket(DurableLeaseTicketState expected, DurableLeaseTicketState actual) =>
        expected.TicketId == actual.TicketId && expected.PoolName == actual.PoolName && expected.Units == actual.Units &&
        expected.ProviderGeneration == actual.ProviderGeneration && expected.ReviewDeadline == actual.ReviewDeadline;

    private static bool HasCompleteDisplayGroup(DurableOwnedObligationState obligation)
    {
        var requirements = obligation.LeaseRequirements; var tickets = obligation.LeaseTickets;
        return requirements.Count > 0 && requirements.All(row => row.Count > 0) &&
            requirements.Select(row => row.PoolName).Distinct(StringComparer.Ordinal).Count() == requirements.Count &&
            tickets.Count == requirements.Count &&
            tickets.Select(row => row.PoolName).Distinct(StringComparer.Ordinal).Count() == tickets.Count &&
            tickets.Count > 0 && tickets.All(row => Guid.TryParse(row.TicketId, out var id) && id != Guid.Empty &&
                row.Units > 0 && row.ProviderGeneration > 0 && requirements.Any(required => required.PoolName == row.PoolName)) &&
            tickets.Select(row => Guid.Parse(row.TicketId)).Distinct().Count() == tickets.Count &&
            requirements.All(required => tickets.Where(row => row.PoolName == required.PoolName).Sum(row => (long)row.Units) == required.Count);
    }
}
