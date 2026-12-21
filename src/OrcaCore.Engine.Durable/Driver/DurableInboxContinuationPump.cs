using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Internal;

namespace OrcaCore.Engine.Durable.Driver;

/// <summary>
/// Discovers accepted inbox records that became eligible outside the accepting process and
/// commits their wait-match transition. The provider commit owns the actual claim through the
/// observed route revisions plus the <c>Received</c> expected state; competing pumps may inspect
/// the same record, but only one can apply it and create the continuation outbox handoff.
/// </summary>
internal sealed class DurableInboxContinuationPump(
    IWorkflowInboxStore inboxStore,
    IWorkflowProjectionStore projectionStore,
    DurableWorkflowRuntime runtime,
    TimeProvider? timeProvider = null,
    int maxFailuresBeforePoison = DurableInboxContinuationPump.DefaultMaxFailuresBeforePoison,
    TimeSpan? initialFailureBackoff = null)
{
    internal const int DefaultMaxFailuresBeforePoison = 5;
    internal static TimeSpan DefaultInitialFailureBackoff { get; } = TimeSpan.FromSeconds(1);

    private long afterAcceptanceSequence;
    private long pumpCount;
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan initialFailureBackoff = ValidateFailureBackoff(
        initialFailureBackoff ?? DefaultInitialFailureBackoff);
    private readonly int maxHandoffFailuresBeforePoison = ValidateFailureCount(maxFailuresBeforePoison);

    internal async Task<int> PumpOnceAsync(int maxCount, CancellationToken cancellationToken,
        CancellationToken admissionToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCount);
        // Selection confers no authority. Stop reads and new handoffs immediately,
        // but let a previously entered provider write settle under the drain token.
        var readToken = admissionToken.CanBeCanceled ? admissionToken : cancellationToken;
        var page = await ReadNextBatchAsync(maxCount, readToken).ConfigureAwait(false);
        var records = page.Records;
        var applied = 0;
        foreach (var record in records)
        {
            if (admissionToken.IsCancellationRequested) return applied;
            if (record.HandoffRetryNotBefore is { } retryNotBefore && retryNotBefore > timeProvider.GetUtcNow())
            {
                continue;
            }

            try
            {
                using var original = new InboxFailureScope(record);
                if (await TryApplyAsync(record, admissionToken, cancellationToken).ConfigureAwait(false))
                {
                    applied++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (admissionToken.IsCancellationRequested)
            {
                return applied;
            }
            catch (Exception exception)
            {
                var failedRecord = exception is InboxHandoffAttemptException attempt
                    ? attempt.Record
                    : record;
                var failure = exception is InboxHandoffAttemptException { InnerException: { } inner }
                    ? inner
                    : exception;
                var candidate = exception as InboxHandoffAttemptException;
                using var handoff = new InboxFailureScope(failedRecord, candidate?.Target, candidate?.Wait);
                await RecordFailureWithoutAbortingBatchAsync(failedRecord, failure, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (page.ForwardCursor is { } forwardCursor)
        {
            Interlocked.Exchange(ref afterAcceptanceSequence, forwardCursor);
        }

        return applied;
    }

    private async Task<(IReadOnlyList<InboxRecord> Records, long? ForwardCursor)> ReadNextBatchAsync(
        int maxCount,
        CancellationToken cancellationToken)
    {
        var capabilities = runtime.Capabilities;
        Task<IReadOnlyList<InboxRecord>> ReadAsync(long after, int limit, DateTimeOffset? retryAt = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (capabilities is null)
                return retryAt is { } due
                    ? inboxStore.ListHandoffRetriesAsync(due, limit, cancellationToken)
                    : inboxStore.ListReceivedAsync(after, limit, cancellationToken);
            if (inboxStore is not IWorkerInboxSelection selection)
                throw new InvalidOperationException("The provider does not support eligible inbox selection.");
            return selection.ListEligibleAsync(capabilities, after, limit, retryAt, cancellationToken);
        }

        var cycle = Interlocked.Increment(ref pumpCount);
        var retryBudget = maxCount == 1
            ? (cycle % 2 == 0 ? 1 : 0)
            : Math.Max(1, maxCount / 2);
        var retryRecords = retryBudget == 0
            ? []
            : await ReadAsync(0, retryBudget, timeProvider.GetUtcNow()).ConfigureAwait(false);
        var forwardBudget = maxCount - retryRecords.Count;
        if (forwardBudget == 0)
        {
            return (retryRecords, null);
        }

        var cursor = Interlocked.Read(ref afterAcceptanceSequence);
        var forwardRecords = await ReadAsync(cursor, maxCount).ConfigureAwait(false);
        if (forwardRecords.Count == 0 && cursor != 0)
        {
            cursor = 0;
            Interlocked.Exchange(ref afterAcceptanceSequence, 0);
            forwardRecords = await ReadAsync(0, maxCount).ConfigureAwait(false);
        }

        var retriedRecords = retryRecords
            .Select(record => new InboxRecordIdentity(record.EventId, record.InstanceId))
            .ToHashSet();
        var selectedForwardRecords = new List<InboxRecord>(Math.Min(forwardBudget, forwardRecords.Count));
        long? forwardCursor = null;
        foreach (var record in forwardRecords)
        {
            forwardCursor = record.AcceptanceSequence;
            if (!retriedRecords.Contains(new InboxRecordIdentity(record.EventId, record.InstanceId)))
            {
                selectedForwardRecords.Add(record);
            }

            if (selectedForwardRecords.Count == forwardBudget)
            {
                break;
            }
        }

        var records = retryRecords.Concat(selectedForwardRecords).ToArray();
        return (records, forwardCursor);
    }

    private async Task RecordFailureWithoutAbortingBatchAsync(
        InboxRecord record,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (record.HandoffFailureCount >= maxHandoffFailuresBeforePoison)
        {
            return;
        }

        var attempt = record.HandoffFailureCount + 1;
        var errorSummary = $"{exception.GetType().Name}: {exception.Message}";
        try
        {
            await inboxStore.RecordHandoffFailureAsync(
                new InboxRecordIdentity(record.EventId, record.InstanceId),
                InboxRecordState.Received,
                record.HandoffFailureCount,
                maxHandoffFailuresBeforePoison,
                timeProvider.GetUtcNow().Add(DurableFailureBackoff.ForAttempt(initialFailureBackoff, attempt)),
                DurableInboxPoisonCodes.InboxContinuationFailed,
                $"Autonomous inbox handoff failed {attempt} times; last: {errorSummary}",
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Failure-state persistence is itself provider work. Keep the accepted record in
            // Received and continue the batch; a healthy provider records the durable retry on
            // the same call, while a broader provider outage is retried by the hosted cycle.
        }
    }

    private static TimeSpan ValidateFailureBackoff(TimeSpan value)
    {
        return value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(initialFailureBackoff),
                value,
                "Backoff must be positive.");
    }

    private static int ValidateFailureCount(int value)
    {
        return value > 0
            ? value
            : throw new ArgumentOutOfRangeException(
                nameof(maxFailuresBeforePoison),
                value,
                "Failure count must be positive.");
    }

    private async Task<bool> TryApplyAsync(
        InboxRecord record,
        CancellationToken admissionToken,
        CancellationToken cancellationToken)
    {
        admissionToken.ThrowIfCancellationRequested();
        if (record.Envelope is not { } envelope)
        {
            await inboxStore.MarkPoisonedAsync(
                new InboxRecordIdentity(record.EventId, record.InstanceId),
                InboxRecordState.Received,
                DurableInboxPoisonCodes.InboxEnvelopeMissing,
                "The accepted inbox record has no normalized event envelope.",
                cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (string.Equals(envelope.Route.Kind, InboxRouteKinds.StartOrDeliver, StringComparison.Ordinal) &&
            record.InstanceId is null)
        {
            var materialization = await runtime
                .TryMaterializePendingStartAsync(envelope, cancellationToken, admissionToken)
                .ConfigureAwait(false);
            if (materialization.Disposition == PendingStartMaterializationDisposition.NotOwned)
            {
                return false;
            }

            if (materialization.Disposition == PendingStartMaterializationDisposition.Unresolvable)
            {
                admissionToken.ThrowIfCancellationRequested();
                await inboxStore.MarkPoisonedAsync(
                    new InboxRecordIdentity(record.EventId),
                    InboxRecordState.Received,
                    materialization.PoisonCode ?? DurableInboxPoisonCodes.StartIntentUnresolvable,
                    materialization.PoisonDetail,
                    cancellationToken).ConfigureAwait(false);
                return false;
            }

            return true;
        }

        var target = await ResolveTargetAsync(record, envelope, admissionToken, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return false;
        }

        var eventName = EventName.Create(envelope.EventName);
        var eventVersion = new EventContractVersion(envelope.EventContractVersion);
        var shared = record.Route is { Kind: InboxRouteKinds.SubscriptionTarget } key ? key.EventName.Value : null;
        var candidate = target.ActiveWaits.FirstOrDefault(wait => shared is not null
                ? wait.Subscription is { } subscription && subscription.Name == shared &&
                    subscription.BindingDigest == record.BindingDigest && subscription.Matches(envelope)
                : wait.Subscription is null && wait.EventName == eventName.Value &&
                    wait.EventContractVersion == eventVersion.Value && wait.CorrelationId.Equals(envelope.CorrelationId));
        if (candidate is null)
        {
            return false;
        }

        var match = await inboxStore.GetMatchSnapshotAsync(
            shared is not null ? new InboxMatchRequest(target.InstanceId, target.DefinitionId, shared) : new InboxMatchRequest(
                target.InstanceId,
                target.DefinitionId,
                eventName,
                eventVersion,
                envelope.CorrelationId),
            admissionToken.CanBeCanceled ? admissionToken : cancellationToken).ConfigureAwait(false);
        admissionToken.ThrowIfCancellationRequested();
        if (match.PendingEvent?.Envelope is not { } pendingEnvelope ||
            match.PendingEvent.HandoffRetryNotBefore > timeProvider.GetUtcNow() ||
            shared is not null && (match.PendingEvent.BindingDigest != record.BindingDigest ||
                match.PendingEvent.Route != record.Route))
        {
            return false;
        }

        DurableCommandResult result;
        try
        {
            result = await runtime.RaiseFacadeEventAsync(
                target.InstanceId,
                pendingEnvelope,
                cancellationToken,
                driveAfterDelivery: false,
                match.PendingEvent.EnvelopeFingerprint,
                match).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InboxHandoffAttemptException(match.PendingEvent, target, candidate, exception);
        }

        // A busy owner, competing match or stale route revision is not a provider
        // failure. Keep the original Received record immediately eligible for a peer.
        return result.Outcome == DurableCommandOutcome.Committed;
    }

    private async Task<WorkflowProjectionSnapshot?> ResolveTargetAsync(
        InboxRecord record,
        DurableEventEnvelope envelope,
        CancellationToken admissionToken,
        CancellationToken cancellationToken)
    {
        var readToken = admissionToken.CanBeCanceled ? admissionToken : cancellationToken;
        switch (envelope.Route.Kind)
        {
            case InboxRouteKinds.Direct:
            case InboxRouteKinds.Correlation or InboxRouteKinds.Subscriptions
                when record.Route?.Kind == InboxRouteKinds.Correlation && record.InstanceId is not null:
            {
                var instanceId = record.InstanceId ?? envelope.Route.InstanceId!;

                var target = await projectionStore.GetAsync(instanceId, readToken).ConfigureAwait(false);
                admissionToken.ThrowIfCancellationRequested();
                if (!target.HasValue)
                {
                    await inboxStore.MarkPoisonedAsync(
                        new InboxRecordIdentity(record.EventId, record.InstanceId),
                        InboxRecordState.Received,
                        DurableInboxPoisonCodes.DirectTargetMissing,
                        "The accepted direct target is no longer present in the provider projection.",
                        cancellationToken).ConfigureAwait(false);
                    return null;
                }

                if (IsTerminal(target.Value.Status))
                {
                    await inboxStore.MarkPoisonedAsync(
                        new InboxRecordIdentity(record.EventId, record.InstanceId),
                        InboxRecordState.Received,
                        DurableInboxPoisonCodes.TargetTerminal,
                        "The direct target became terminal before this accepted event matched a wait.",
                        cancellationToken).ConfigureAwait(false);
                    return null;
                }

                return target.Value;
            }
            case InboxRouteKinds.Correlation or InboxRouteKinds.Subscriptions
                when record.InstanceId is null && envelope.Route.DefinitionId is { } definitionId:
            {
                var candidates = await projectionStore.FindActiveWaitsAsync(
                    definitionId,
                    EventName.Create(envelope.EventName),
                    new EventContractVersion(envelope.EventContractVersion),
                    envelope.CorrelationId,
                    readToken).ConfigureAwait(false);
                admissionToken.ThrowIfCancellationRequested();
                if (candidates.Count <= 1)
                {
                    return candidates.SingleOrDefault();
                }

                await inboxStore.MarkPoisonedAsync(
                    new InboxRecordIdentity(record.EventId, record.InstanceId),
                    InboxRecordState.Received,
                    DurableInboxPoisonCodes.AmbiguousActiveWait,
                    "More than one persisted wait is eligible for the accepted correlation route.",
                    cancellationToken).ConfigureAwait(false);
                return null;
            }
            case InboxRouteKinds.DefinitionFanout or InboxRouteKinds.Subscriptions when record.InstanceId is { } fanoutTargetId:
            {
                var target = await projectionStore.GetAsync(fanoutTargetId, readToken).ConfigureAwait(false);
                admissionToken.ThrowIfCancellationRequested();
                if (!target.HasValue)
                {
                    await inboxStore.MarkPoisonedAsync(
                        new InboxRecordIdentity(record.EventId, fanoutTargetId),
                        InboxRecordState.Received,
                        DurableInboxPoisonCodes.FanoutTargetMissing,
                        "The instance captured by the committed fanout snapshot is no longer present.",
                        cancellationToken).ConfigureAwait(false);
                    return null;
                }

                if (IsTerminal(target.Value.Status))
                {
                    await inboxStore.MarkPoisonedAsync(
                        new InboxRecordIdentity(record.EventId, fanoutTargetId),
                        InboxRecordState.Received,
                        DurableInboxPoisonCodes.FanoutTargetTerminal,
                        "The instance captured by the fanout snapshot became terminal before delivery.",
                        cancellationToken).ConfigureAwait(false);
                    return null;
                }

                return target.Value;
            }
            case InboxRouteKinds.StartOrDeliver when record.InstanceId is { } startTargetId:
            {
                var target = await projectionStore.GetAsync(startTargetId, readToken).ConfigureAwait(false);
                admissionToken.ThrowIfCancellationRequested();
                if (!target.HasValue)
                {
                    await inboxStore.MarkPoisonedAsync(
                        new InboxRecordIdentity(record.EventId, startTargetId),
                        InboxRecordState.Received,
                        DurableInboxPoisonCodes.StartTargetMissing,
                        "The materialized start target is no longer present in the provider projection.",
                        cancellationToken).ConfigureAwait(false);
                    return null;
                }

                if (IsTerminal(target.Value.Status))
                {
                    await inboxStore.MarkPoisonedAsync(
                        new InboxRecordIdentity(record.EventId, startTargetId),
                        InboxRecordState.Received,
                        DurableInboxPoisonCodes.StartTargetTerminal,
                        "The materialized start target became terminal before delivery.",
                        cancellationToken).ConfigureAwait(false);
                    return null;
                }

                return target.Value;
            }
            default:
                return null;
        }
    }

    private static bool IsTerminal(WorkflowInstanceStatus status) =>
        status is WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Failed or
            WorkflowInstanceStatus.TimedOut or WorkflowInstanceStatus.Cancelled or
            WorkflowInstanceStatus.Terminated;

    private sealed class InboxHandoffAttemptException(InboxRecord record, WorkflowProjectionSnapshot target,
        WorkflowProjectionActiveWaitSnapshot wait, Exception innerException)
        : Exception("The autonomous inbox handoff attempt failed.", innerException)
    {
        internal InboxRecord Record { get; } = record;
        internal WorkflowProjectionSnapshot Target { get; } = target;
        internal WorkflowProjectionActiveWaitSnapshot Wait { get; } = wait;
    }
}
