using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Dag;

namespace OrcaCore.Engine.Durable.Execution;

internal sealed class DurableCommitPipeline(
    IWorkflowEventStore eventStore,
    DurableCommitMaterializer commitMaterializer,
    DurableResourcePoolCommitEffects resourcePoolCommitEffects,
    Action<InstanceId>? onTerminalCommitted = null,
    Driver.DurableContinuationWake? wake = null,
    Action<Guid, Guid[]>? retireLocal = null)
{
    internal async Task<DurableCommandResult> CommitAsync(
        InstanceId instanceId,
        DurableWorkflowAggregate aggregate,
        DurableDecision decision,
        DurableInboxDelivery? inboxDelivery,
        CancellationToken cancellationToken,
        DurableLifecyclePublicationContext? lifecycleContext = null)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        ArgumentNullException.ThrowIfNull(decision);

        if (decision.Events.Count == 0 && decision.Checkpoint is null)
        {
            return await CommitNoMutationAsync(
                instanceId,
                aggregate.StreamVersion,
                decision,
                inboxDelivery,
                cancellationToken)
                .ConfigureAwait(false);
        }

        var batch = commitMaterializer.CreateBatch(instanceId, aggregate.StreamVersion, decision, aggregate, inboxDelivery, lifecycleContext);
        var dagJoin = await DurableDagTerminalNotice.CreateAsync(eventStore, aggregate, decision, cancellationToken).ConfigureAwait(false);
        if (dagJoin is not null) batch = batch with { OutboxRecords = batch.OutboxRecords.Concat([dagJoin]).ToArray() };
        Result<AppendEventsResult> appendResult;
        try
        {
            appendResult = await eventStore.AppendAsync(batch, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (decision.Local is not null)
        {
            // Even caller cancellation may race a committed authorization.
            // Hand off the tentative debit before this visit unwinds.
            decision.Local.Uncertain(batch);
            cancellationToken.ThrowIfCancellationRequested();
            return new DurableCommandResult(DurableCommandOutcome.Conflict,
                "Local admission reply lost. Reload the durable decision.", aggregate.StreamVersion);
        }
        catch (Exception) when (batch.Ordinary is not null && !cancellationToken.IsCancellationRequested)
        {
            // Resolve only after taking the same authority lock as the original writer.
            // Even a proven commit cannot authorize entry from the lost-reply path.
            if (eventStore is not IOrdinaryAdmissionStore store ||
                !await store.UpdateAuthorityAsync(instanceId.Value, (row, _) => row.ResolveOrdinary(batch) ||
                    batch.Parking is { } option && row.OrdinaryWaits?.GetValueOrDefault(option.Id)?.Request == batch.Ordinary,
                    cancellationToken).ConfigureAwait(false)) throw;
            return new DurableCommandResult(DurableCommandOutcome.Conflict,
                "Ordinary decision committed without acknowledgement. Reload its checkpoint.", batch.Checkpoint!.StreamVersion);
        }

        if (appendResult.IsFailure)
        {
            if (batch.Ordinary is not null) Diagnostics.OrcaCoreDurableDiagnostics.RecordResource("stale");
            // A scoped reservation belongs to the durable occurrence. Another worker may
            // already have committed this very ticket, or may recover it after host loss.
            if (!decision.HasScopedReservation)
                await resourcePoolCommitEffects.RollBackAcquiresAsync(decision.Events, cancellationToken).ConfigureAwait(false);
            // Conditional append misses are ordinary handoff races. A provider can
            // also return a real failure as a result instead of throwing it.
            if (inboxDelivery?.Match is not null && appendResult.Error is not WorkflowConcurrencyException)
                throw appendResult.Error;
            return new DurableCommandResult(
                DurableCommandOutcome.Conflict,
                appendResult.Error.Message,
                aggregate.StreamVersion);
        }

        var parked = appendResult.Value.Parked;
        decision.Local?.Confirm(parked is not null);
        if (batch.WaitIds is { } retained)
            retireLocal?.Invoke(instanceId.Value, parked is null ? retained : [.. retained, parked.Id]);
        if (appendResult.Value.ResourceWake) wake?.SignalResource();
        if (parked is not null)
        {
            Diagnostics.OrcaCoreDurableDiagnostics.RecordResource(parked.Reason.ToString(),
                parked.Due - parked.CheckedAt, parked.CompetingClasses);
            wake?.ScheduleResource(parked.Due - parked.CheckedAt);
            return new DurableCommandResult(DurableCommandOutcome.Committed, null, appendResult.Value.NewVersion)
                { Parked = parked };
        }

        if (batch.Ordinary is not null) Diagnostics.OrcaCoreDurableDiagnostics.RecordResource("admitted");

        // Notify only after the provider committed an actual runnable obligation.
        // A deferred timer, duplicate delivery or elected workflow timeout cannot wake
        // a worker on the strength of the timer claim alone.
        if (wake is not null && decision.Events.Any(row => row is WorkflowTimerFiredEvent) &&
            batch.OutboxRecords.Any(row => row.Kind == OutboxKinds.Continue))
        {
            if (DurableInstanceOwner.For(instanceId) is { } owner) owner.WakeOnRelease(wake);
            else wake.Signal();
        }

        if (decision.Events.Any(row => row is WorkflowCompletedEvent || row is WorkflowTerminalEvent))
            onTerminalCommitted?.Invoke(instanceId);
        await resourcePoolCommitEffects.ReleaseCommittedTicketsAsync(decision.Events, decision.Checkpoint, cancellationToken)
            .ConfigureAwait(false);
        var version = appendResult.Value.NewVersion;
        if (decision.Checkpoint is { } checkpoint && decision.Events.Count > 0)
        {
            var settled = await resourcePoolCommitEffects.SettleStoppedReservationsAsync(
                eventStore, checkpoint, decision.Events[^1].OccurredAt, cancellationToken).ConfigureAwait(false);
            if (settled != checkpoint.StreamVersion)
            {
                if (!DurableScopedReservationRecovery.IsTerminal(checkpoint))
                    return new DurableCommandResult(DurableCommandOutcome.Conflict, "Reload compensated lease occurrence.", settled);
                version = settled;
            }
        }

        return new DurableCommandResult(
            DurableCommandOutcome.Committed,
            null,
            version,
            decision.EvictAfterCommit);
    }

    private async Task<DurableCommandResult> CommitNoMutationAsync(
        InstanceId instanceId,
        StreamVersion expectedVersion,
        DurableDecision decision,
        DurableInboxDelivery? inboxDelivery,
        CancellationToken cancellationToken)
    {
        if (inboxDelivery is { Match: not null })
        {
            return new DurableCommandResult(
                DurableCommandOutcome.NoOp,
                "The pending event lost the serialized wait/timer race and remains available.",
                expectedVersion);
        }

        if (inboxDelivery is { } poisonedDelivery)
        {
            return await CommitInboxOnlyAsync(
                instanceId,
                expectedVersion,
                poisonedDelivery,
                InboxRecordState.Poisoned,
                DurableCommandOutcome.Poisoned,
                "No active wait matched the inbound event.",
                cancellationToken)
                .ConfigureAwait(false);
        }

        if (decision.EvictAfterCommit)
        {
            return new DurableCommandResult(
                DurableCommandOutcome.Evicted,
                "Instance is evictable from hot memory.",
                expectedVersion,
                true);
        }

        return new DurableCommandResult(
            DurableCommandOutcome.NoOp,
            "Command produced no durable events.",
            expectedVersion);
    }

    private async Task<DurableCommandResult> CommitInboxOnlyAsync(
        InstanceId instanceId,
        StreamVersion expectedVersion,
        DurableInboxDelivery delivery,
        InboxRecordState state,
        DurableCommandOutcome successOutcome,
        string successMessage,
        CancellationToken cancellationToken)
    {
        var appendResult = await eventStore
            .AppendAsync(
                commitMaterializer.CreateInboxOnlyBatch(instanceId, expectedVersion, delivery, state),
                cancellationToken)
            .ConfigureAwait(false);

        return appendResult.Match(
            success => new DurableCommandResult(successOutcome, successMessage, success.NewVersion),
            error => new DurableCommandResult(DurableCommandOutcome.Conflict, error.Message, expectedVersion));
    }
}

internal sealed record DurableInboxDelivery(
    EventId EventId,
    string EnvelopeFingerprint,
    DurableEventEnvelope Envelope)
{
    internal InboxMatchSnapshot? Match { get; init; }

    internal InstanceId? TargetInstanceId { get; init; }
}
