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
    private const int MaxPublicationAttempts = 8;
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
        for (var retry = 0; retry < MaxPublicationAttempts; retry++)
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
            if (retainedRelease.HasValue)
            {
                if (retainedRelease.Value.ConfirmationId is null)
                    return ProtectedWorkStopConfirmationStatus.TokenNotFound;

                if (await PublishAcceptedAsync(target, retainedRelease.Value, releasedByThisCall, cancellationToken)
                        .ConfigureAwait(false) == ConfirmationState.Reload)
                    continue;
                return LeaseConfirmationTransitions.Accepted(releasedByThisCall);
            }

            // Never resubmit an accepted release when its proof cannot be read.
            if (releasedByThisCall)
                throw new InvalidOperationException("The accepted stop confirmation receipt is unavailable.");

            if (LeaseConfirmationTransitions.CheckLifecycle(target?.Obligation.LeasePhase,
                    target?.Obligation.AcceptedConfirmationId is not null) is { } refusal)
            {
                if (refusal == ProtectedWorkStopConfirmationStatus.NotConfirmable)
                    OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                        target!.Obligation, LeaseReconciliationResult.NotConfirmable);
                return refusal;
            }

            var providerResult = await processor.ConfirmAndReleaseResourceHolderAsync(
                new ResourcePoolStopConfirmationRequest(
                    target!.InstanceId,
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

            if (await PublishAcceptedAsync(target, winner.Value, releasedByThisCall, cancellationToken)
                    .ConfigureAwait(false) != ConfirmationState.Reload)
                return LeaseConfirmationTransitions.Accepted(releasedByThisCall);
        }

        throw new InvalidOperationException(
            "Lease stop confirmation could not serialize after repeated conflicts.");
    }

    private async Task<ConfirmationState> PublishAcceptedAsync(
        LeaseRecord? target, ResourcePoolReleaseEvidence receipt, bool wonThisCall, CancellationToken token)
    {
        // The provider authenticates the accepted binding independently of the
        // workflow display. Only full grant evidence can close a quarantine.
        if (target is null) return ConfirmationState.EvidenceOnly;
        var winner = receipt.ConfirmationId!.Value;
        var legacy = target.Obligation.LeasePhase == nameof(DurableLeaseObligationPhase.Released);
        if (legacy && target.Obligation.AcceptedConfirmationId == winner)
            return ConfirmationState.Published;
        if (!legacy && !await CanCloseAsync(target, receipt, token).ConfigureAwait(false))
            return ConfirmationState.EvidenceOnly;

        var result = await CommitReleasedTombstoneAsync(target, winner, token,
            legacy ? null : receipt.ReleasedTickets).ConfigureAwait(false);
        var state = legacy ? ConfirmationState.CorrectingLegacyId : ConfirmationState.PendingRepair;
        var signal = await PublicationSignalAsync(target, result, token).ConfigureAwait(false);
        if (!LeaseConfirmationTransitions.CanTransition(state, signal, out var next))
            throw new InvalidOperationException($"Invalid confirmation transition: {state}, {signal}.");
        if (next == ConfirmationState.Published && !legacy && !wonThisCall)
            OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                target.Obligation, LeaseReconciliationResult.RecoveredRelease);
        return next;
    }

    private async Task<ConfirmationSignal> PublicationSignalAsync(
        LeaseRecord target, DurableCommandResult result, CancellationToken token)
    {
        if (result.Outcome == DurableCommandOutcome.Committed) return ConfirmationSignal.Committed;
        if (result.Outcome != DurableCommandOutcome.Conflict)
            throw new InvalidOperationException($"Confirmation publication failed: {result.Outcome}.");
        if (result.Conflict == DurableCommandConflict.OwnerRetired || processor.Runtime.Authority is not { } authority ||
            target.Obligation.LeasePhase != nameof(DurableLeaseObligationPhase.Quarantined))
            return ConfirmationSignal.Stale;

        var position = ProtectedPosition.From(target.Checkpoint);
        var key = target.Obligation.ProtectionToken!;
        // Inspect the current owner and exact repair duty in one authority turn.
        // A stale read, expired grant or completed concurrent closure needs a reload.
        return await authority.UpdateAuthorityAsync(target.InstanceId.Value, (row, now) =>
        {
            if (row.Purged || row.ProtectedHead != position || row.EvidenceCheckAt is not null ||
                row.Partition != processor.Runtime.Partition || !row.PendingConfirmations.Contains(key) ||
                !row.DispositionReceipts.ContainsKey(key))
                return ConfirmationSignal.Stale;
            if (StopPending(row, now))
                return ConfirmationSignal.StopPending;
            return result.Conflict == DurableCommandConflict.OwnerUnavailable &&
                   row.Current is { } owner && row.Owns(owner, now)
                ? ConfirmationSignal.OwnerBusy : ConfirmationSignal.Stale;
        }, token).ConfigureAwait(false);
    }

    private static bool StopPending(InstanceAuthority row, DateTimeOffset now) =>
        !row.Terminal && (row.PendingFailure || row.ElectedStop is not null ||
            row.Control != InstanceControl.None || row.WorkflowDeadline <= row.Observe(now));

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

    private async Task<DurableCommandResult> CommitReleasedTombstoneAsync(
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
        return await processor.ProcessAsync(
            new DurableLeaseStopConfirmedCommand(
                CommandId.New(),
                target.InstanceId,
                timeProvider.GetUtcNow(),
                target.Obligation.HolderKey ??
                    throw new InvalidOperationException(
                        "A retained lease tombstone has no holder key."),
                updated)
            {
                ExpectedStreamVersion = target.Checkpoint.StreamVersion
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<int> ReconcileReleaseGapsAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        var reconciled = 0;
        for (var retry = 0; retry < MaxPublicationAttempts; retry++)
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
                var outcome = evidence.HasValue && evidence.Value.ConfirmationId is not null
                    ? await PublishAcceptedAsync(candidate, evidence.Value, false, cancellationToken).ConfigureAwait(false)
                    : ConfirmationState.EvidenceOnly;
                if (outcome == ConfirmationState.Published)
                    reconciled++;
                else if (outcome == ConfirmationState.EvidenceOnly)
                    OrcaCoreDurableDiagnostics.RecordResourcePoolReconciliation(
                        candidate.Obligation, LeaseReconciliationResult.HeldAmbiguous);
                else if (outcome == ConfirmationState.Deferred)
                    return reconciled;
                else if (outcome == ConfirmationState.Reload)
                {
                    // Never delay evidence inspection or an intervening control election.
                    if (processor.Runtime.Authority is { } authority &&
                        await authority.UpdateAuthorityAsync(instanceId.Value, (row, now) =>
                            row.EvidenceCheckAt is not null || StopPending(row, now), cancellationToken).ConfigureAwait(false))
                        return reconciled;
                    conflict = true;
                    break;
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
            target.Checkpoint.StreamVersion, target.Envelope, target.Obligation, target.Checkpoint.RuntimeState.ActiveResourceTickets, token).ConfigureAwait(false);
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
                yield return new LeaseRecord(instanceId, checkpoint, envelope, obligation, index);
        }
    }

    private sealed record LeaseRecord(
        InstanceId InstanceId,
        CheckpointWrite Checkpoint,
        DurableExecutionEnvelopeV2 Envelope,
        DurableOwnedObligationState Obligation,
        int ObligationIndex);
}
