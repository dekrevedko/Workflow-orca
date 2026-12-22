using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed class DurableResourceLeaseRecovery(
    DurableCommandProcessor processor,
    IWorkflowProjectionStore projections,
    TimeProvider? timeProvider = null,
    Func<InstanceId[], CancellationToken, Task<CheckpointWrite[]>>? batch = null)
{
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;

    public async ValueTask<ProtectedWorkStopConfirmationStatus> ConfirmProtectedWorkStoppedAsync(
        LeaseProtectionToken protectionToken,
        StopConfirmationId confirmationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(protectionToken);
        ArgumentNullException.ThrowIfNull(confirmationId);

        // Publishing the workflow checkpoint can lose a CAS after our release already committed.
        var releasedByThisCall = false;
        for (var retry = 0; retry < 8; retry++)
        {
            var retainedBinding = await processor.GetResourceConfirmationBindingAsync(
                confirmationId,
                cancellationToken).ConfigureAwait(false);
            if (retainedBinding.HasValue &&
                !retainedBinding.Value.Equals(protectionToken))
            {
                return ProtectedWorkStopConfirmationStatus.ConfirmationConflict;
            }

            var retainedRelease = await processor.GetResourceReleaseEvidenceAsync(
                protectionToken,
                cancellationToken).ConfigureAwait(false);
            var leases = await LoadLeaseRecordsAsync(cancellationToken).ConfigureAwait(false);
            if (!retainedBinding.HasValue && await HasForeignWorkflowBindingAsync(
                    leases, protectionToken, confirmationId, cancellationToken).ConfigureAwait(false))
            {
                return ProtectedWorkStopConfirmationStatus.ConfirmationConflict;
            }

            var target = leases.SingleOrDefault(record =>
                string.Equals(
                    record.Obligation.ProtectionToken,
                    protectionToken.Value,
                    StringComparison.Ordinal));
            if (retainedRelease.HasValue &&
                retainedRelease.Value.ConfirmationId is not null)
            {
                // An already released tombstone may carry a losing confirmation ID from an older writer.
                // Closing a still-detached lease requires evidence for its complete original grant.
                var correctLegacyId = target is not null &&
                    target.Obligation.LeasePhase == nameof(DurableLeaseObligationPhase.Released) &&
                    target.Obligation.AcceptedConfirmationId != retainedRelease.Value.ConfirmationId.Value;
                var closeQuarantine = target is not null &&
                    await CanCloseAsync(target, retainedRelease.Value, cancellationToken).ConfigureAwait(false);
                if (target is not null && (correctLegacyId || closeQuarantine))
                {
                    var closed = await CommitReleasedTombstoneAsync(
                        target,
                        retainedRelease.Value.ConfirmationId.Value,
                        cancellationToken,
                        closeQuarantine ? retainedRelease.Value.ReleasedTickets : null).ConfigureAwait(false);
                    if (closed == DurableCommandOutcome.Conflict)
                    {
                        continue;
                    }

                    if (closed == DurableCommandOutcome.Committed && closeQuarantine && !releasedByThisCall)
                        OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                            target.Obligation, LeaseReconciliationResult.RecoveredRelease);
                }

                return releasedByThisCall
                    ? ProtectedWorkStopConfirmationStatus.Released
                    : ProtectedWorkStopConfirmationStatus.AlreadyConfirmed;
            }

            if (retainedRelease.HasValue &&
                retainedRelease.Value.ConfirmationId is null)
            {
                return ProtectedWorkStopConfirmationStatus.TokenNotFound;
            }

            if (target is null)
            {
                return ProtectedWorkStopConfirmationStatus.TokenNotFound;
            }

            if (target.Obligation.AcceptedConfirmationId is not null)
            {
                return releasedByThisCall && target.Obligation.AcceptedConfirmationId == confirmationId.Value
                    ? ProtectedWorkStopConfirmationStatus.Released
                    : ProtectedWorkStopConfirmationStatus.AlreadyConfirmed;
            }

            if (target.Obligation.LeasePhase ==
                nameof(DurableLeaseObligationPhase.Released))
            {
                return ProtectedWorkStopConfirmationStatus.TokenNotFound;
            }

            if (target.Obligation.LeasePhase !=
                nameof(DurableLeaseObligationPhase.Quarantined))
            {
                OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                    target.Obligation, LeaseReconciliationResult.NotConfirmable);
                return ProtectedWorkStopConfirmationStatus.NotConfirmable;
            }

            var providerResult = await processor.ConfirmAndReleaseResourceHolderAsync(
                new ResourcePoolStopConfirmationRequest(
                    target.InstanceId,
                    target.Obligation.HolderKey ??
                        throw new InvalidOperationException(
                            "A quarantined lease has no holder key."),
                    protectionToken,
                    confirmationId,
                    timeProvider.GetUtcNow()),
                cancellationToken).ConfigureAwait(false);
            switch (providerResult)
            {
                case ResourcePoolStopConfirmationStatus.ConfirmationConflict:
                    return ProtectedWorkStopConfirmationStatus.ConfirmationConflict;
                case ResourcePoolStopConfirmationStatus.TokenNotFound:
                    return ProtectedWorkStopConfirmationStatus.TokenNotFound;
                case ResourcePoolStopConfirmationStatus.AlreadyConfirmed:
                    break;
                case ResourcePoolStopConfirmationStatus.Released:
                    // The provider has committed. Retrying the workflow CAS or replaying
                    // the receipt cannot earn another confirmation release.
                    if (!releasedByThisCall)
                        OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                            target.Obligation, LeaseReconciliationResult.ConfirmationRelease);
                    releasedByThisCall = true;
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unknown provider stop-confirmation result '{providerResult}'.");
            }

            var winner = await processor.GetResourceReleaseEvidenceAsync(
                protectionToken, cancellationToken).ConfigureAwait(false);
            if (!winner.HasValue || winner.Value.ConfirmationId is null)
            {
                continue;
            }

            // Both provider outcomes describe governance. Only a receipt for the original
            // grant authorizes closing this workflow's quarantined obligation.
            if (!await CanCloseAsync(target, winner.Value, cancellationToken).ConfigureAwait(false))
            {
                return releasedByThisCall
                    ? ProtectedWorkStopConfirmationStatus.Released
                    : ProtectedWorkStopConfirmationStatus.AlreadyConfirmed;
            }

            var commit = await CommitReleasedTombstoneAsync(
                target,
                winner.Value.ConfirmationId.Value,
                cancellationToken, winner.Value.ReleasedTickets).ConfigureAwait(false);
            if (commit == DurableCommandOutcome.Committed)
            {
                if (!releasedByThisCall)
                    OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                        target.Obligation, LeaseReconciliationResult.RecoveredRelease);
                return releasedByThisCall
                    ? ProtectedWorkStopConfirmationStatus.Released
                    : ProtectedWorkStopConfirmationStatus.AlreadyConfirmed;
            }

            if (commit != DurableCommandOutcome.Conflict)
            {
                return ProtectedWorkStopConfirmationStatus.TokenNotFound;
            }
        }

        throw new InvalidOperationException(
            "Lease stop confirmation could not serialize after repeated conflicts.");
    }

    private async Task<bool> HasForeignWorkflowBindingAsync(
        IReadOnlyList<LeaseRecord> leases,
        LeaseProtectionToken requestedToken,
        StopConfirmationId confirmationId,
        CancellationToken cancellationToken)
    {
        foreach (var record in leases)
        {
            var obligation = record.Obligation;
            if (obligation.AcceptedConfirmationId != confirmationId.Value ||
                obligation.ProtectionToken == requestedToken.Value)
            {
                continue;
            }

            // An older checkpoint may name the losing confirmer. Its token's durable
            // receipt takes precedence; without a receipt the checkpoint is the evidence.
            var receipt = await processor.GetResourceReleaseEvidenceAsync(
                LeaseProtectionToken.Parse(obligation.ProtectionToken!), cancellationToken).ConfigureAwait(false);
            if (!receipt.HasValue || confirmationId.Equals(receipt.Value.ConfirmationId))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<DurableCommandOutcome> CommitReleasedTombstoneAsync(
        LeaseRecord target,
        string? confirmationId,
        CancellationToken cancellationToken,
        IReadOnlyList<ResourcePoolTicket>? releasedTickets = null)
    {
        var obligations = target.Envelope.OwnedObligations.ToArray();
        obligations[target.ObligationIndex] = target.Obligation with
        {
            LeasePhase = nameof(DurableLeaseObligationPhase.Released),
            AcceptedConfirmationId = confirmationId,
            LeaseTickets = releasedTickets is null ? target.Obligation.LeaseTickets : DurableLeaseGrantAuthority.Retain(releasedTickets)
        };
        var updated = target.Envelope with { OwnedObligations = obligations };
        var commit = await processor.ProcessAsync(
            new DurableLeaseStopConfirmedCommand(
                CommandId.New(),
                target.InstanceId,
                timeProvider.GetUtcNow(),
                target.Obligation.HolderKey ??
                    throw new InvalidOperationException(
                        "A retained lease tombstone has no holder key."),
                updated)
            {
                ExpectedStreamVersion = target.StreamVersion
            },
            cancellationToken).ConfigureAwait(false);
        return commit.Outcome;
    }

    internal async ValueTask<int> ReconcileReleaseGapsAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        var reconciled = 0;
        for (var retry = 0; retry < 8; retry++)
        {
            var conflict = false;
            // A start reconciles only this instance. Confirmation still needs
            // discovery across all owners to reject a foreign confirmation ID.
            var checkpoint = await processor.EventStore.LoadCheckpointAsync(instanceId, cancellationToken)
                .ConfigureAwait(false);
            if (!checkpoint.HasValue) return reconciled;
            foreach (var candidate in ReadLeaseRecords(instanceId, checkpoint.Value))
            {
                if (candidate.Obligation.LeasePhase != nameof(DurableLeaseObligationPhase.Quarantined)) continue;
                var token = LeaseProtectionToken.Parse(
                    candidate.Obligation.ProtectionToken ??
                    throw new InvalidOperationException(
                        "A release-gap candidate has no protection token."));
                var evidence = await processor.GetResourceReleaseEvidenceAsync(
                    token,
                    cancellationToken).ConfigureAwait(false);
                if (!evidence.HasValue || !await CanCloseAsync(candidate, evidence.Value, cancellationToken).ConfigureAwait(false))
                {
                    OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                        candidate.Obligation, LeaseReconciliationResult.HeldAmbiguous);
                    continue;
                }

                var outcome = await CommitReleasedTombstoneAsync(
                    candidate,
                    evidence.Value.ConfirmationId?.Value,
                    cancellationToken, evidence.Value.ReleasedTickets).ConfigureAwait(false);
                if (outcome == DurableCommandOutcome.Conflict)
                {
                    // A deadline can become due while we read a receipt. The
                    // caller must still reach its stop election, including on
                    // StartOrGet before it takes the next execution grant.
                    if (processor.Runtime.Authority is { } authority &&
                        await authority.UpdateAuthorityAsync(instanceId.Value, (row, now) =>
                            row.EvidenceCheckAt is not null || !row.Terminal &&
                            (row.PendingFailure || row.ElectedStop is not null ||
                             row.Control != InstanceControl.None || row.WorkflowDeadline <= row.Observe(now)),
                            cancellationToken).ConfigureAwait(false))
                        return reconciled;
                    conflict = true;
                    break;
                }

                if (outcome == DurableCommandOutcome.Committed)
                {
                    OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                        candidate.Obligation, LeaseReconciliationResult.RecoveredRelease);
                    reconciled++;
                }
            }

            if (!conflict)
            {
                return reconciled;
            }
        }

        throw new InvalidOperationException(
            "Lease release-gap reconciliation could not serialize after repeated conflicts.");
    }

    internal static bool CanCloseQuarantinedLease(
        InstanceId instanceId, DurableOwnedObligationState obligation,
        IReadOnlyList<ResourcePoolTicket> workflowTickets, ResourcePoolReleaseEvidence receipt)
        => obligation.LeasePhase == nameof(DurableLeaseObligationPhase.Quarantined) &&
           receipt.ConfirmationId is not null && MatchesRelease(instanceId, obligation, workflowTickets, receipt);

    internal static bool MatchesRelease(
        InstanceId instanceId, DurableOwnedObligationState obligation,
        IReadOnlyList<ResourcePoolTicket> workflowTickets, ResourcePoolReleaseEvidence receipt)
    {
        if (!instanceId.Equals(receipt.HolderInstanceId) ||
            !string.Equals(obligation.HolderKey, receipt.HolderKey, StringComparison.Ordinal) ||
            !string.Equals(obligation.ProtectionToken, receipt.ProtectionToken?.Value, StringComparison.Ordinal))
        {
            return false;
        }

        if (!DurableLeaseGrantAuthority.IsCompleteGroup(instanceId, obligation, workflowTickets) ||
            !DurableLeaseGrantAuthority.IsCompleteGroup(instanceId, obligation, receipt.ReleasedTickets)) return false;
        return workflowTickets.Count == receipt.ReleasedTickets.Count && workflowTickets.All(expected =>
            receipt.ReleasedTickets.Any(actual => actual.TicketId == expected.TicketId &&
                actual.PoolName == expected.PoolName && actual.Count == expected.Count &&
                actual.ProviderGeneration == expected.ProviderGeneration && actual.ReviewDeadline == expected.ReviewDeadline &&
                actual.AcquiredAt == expected.AcquiredAt && actual.ExpiresAt == expected.ExpiresAt));
    }

    private async Task<bool> CanCloseAsync(LeaseRecord target, ResourcePoolReleaseEvidence receipt, CancellationToken token)
    {
        if (target.Obligation.LeasePhase != nameof(DurableLeaseObligationPhase.Quarantined) ||
            !target.InstanceId.Equals(receipt.HolderInstanceId) || target.Obligation.HolderKey != receipt.HolderKey ||
            target.Obligation.ProtectionToken != receipt.ProtectionToken?.Value || receipt.ReleasedTickets.Count == 0) return false;
        var original = await DurableLeaseGrantAuthority.ResolveAsync(processor.EventStore, target.InstanceId,
            target.StreamVersion, target.Envelope, target.Obligation, target.ActiveTickets, token).ConfigureAwait(false);
        return CanCloseQuarantinedLease(target.InstanceId, target.Obligation, original, receipt);
    }

    private async Task<IReadOnlyList<LeaseRecord>> LoadLeaseRecordsAsync(
        CancellationToken cancellationToken)
    {
        var snapshots = await projections.ListLeaseRecoveryCandidatesAsync(cancellationToken).ConfigureAwait(false);
        var records = new List<LeaseRecord>();
        await foreach (var (snapshot, checkpoint) in LeaseCheckpointReader.ReadAsync(
                           processor.EventStore, snapshots, batch, cancellationToken).ConfigureAwait(false))
            records.AddRange(ReadLeaseRecords(snapshot.InstanceId, checkpoint));

        return records;
    }

    private static IEnumerable<LeaseRecord> ReadLeaseRecords(InstanceId instanceId, CheckpointWrite checkpoint)
    {
        if (checkpoint.ContentType != DurableExecutionEnvelopeV2.ContentType) yield break;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        for (var index = 0; index < envelope.OwnedObligations.Count; index++)
        {
            var obligation = envelope.OwnedObligations[index];
            if (obligation.Kind == DurableOwnedObligationKind.Resource && obligation.ProtectionToken is not null)
                yield return new LeaseRecord(instanceId, checkpoint.StreamVersion, envelope, obligation,
                    checkpoint.RuntimeState.ActiveResourceTickets, index);
        }
    }

    private sealed record LeaseRecord(
        InstanceId InstanceId,
        StreamVersion StreamVersion,
        DurableExecutionEnvelopeV2 Envelope,
        DurableOwnedObligationState Obligation,
        IReadOnlyList<ResourcePoolTicket> ActiveTickets,
        int ObligationIndex);
}
