using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Internal;

namespace OrcaCore.Engine.Durable;

internal sealed class DurableWorkflowEventIngressCore(
    DurableWorkflowRuntime runtime,
    IWorkflowProjectionStore projectionStore,
    IWorkflowInboxStore inboxStore,
    bool driveAfterAcceptance = true)
{
    private const int MaximumDefinitionFanoutTargets = 1024;

    internal ValueTask<WorkflowEventAcceptanceResult> AcceptAsync(
        WorkflowInboundEvent inboundEvent,
        CancellationToken cancellationToken = default) =>
        AcceptCoreAsync(
            inboundEvent,
            DurableInboundEventNormalizer.Normalize(inboundEvent),
            cancellationToken);

    internal ValueTask<WorkflowEventAcceptanceResult> AcceptAsync<TPayload>(
        WorkflowInboundEvent<TPayload> inboundEvent,
        CancellationToken cancellationToken = default) =>
        AcceptCoreAsync(
            inboundEvent,
            DurableInboundEventNormalizer.Normalize(inboundEvent),
            cancellationToken);

    private async ValueTask<WorkflowEventAcceptanceResult> AcceptCoreAsync(
        WorkflowInboundEvent inboundEvent,
        NormalizedDurableInboundEvent normalized,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inboundEvent);
        cancellationToken.ThrowIfCancellationRequested();
        var prior = await inboxStore.GetByEventIdAsync(inboundEvent.EventId, cancellationToken)
            .ConfigureAwait(false);
        if (prior.HasValue)
        {
            var classified = ClassifyExisting(prior.Value, normalized.Fingerprint);
            if (classified is WorkflowEventAcceptanceResult.Duplicate)
            {
                await TryDeliverOwnedAsync(() => TryDeliverPreviouslyAcceptedAsync(
                    inboundEvent,
                    normalized.Envelope,
                    normalized.Envelope.CorrelationId,
                    cancellationToken)).ConfigureAwait(false);
            }

            return classified;
        }

        runtime.EnsureCatalogInstalled();
        if (runtime.Contracts is { } contracts && !contracts.CanRead(inboundEvent.EventContract))
        {
            // An identical delivery may have committed on another host during validation.
            prior = await inboxStore.GetByEventIdAsync(inboundEvent.EventId, cancellationToken).ConfigureAwait(false);
            if (prior.HasValue) return ClassifyExisting(prior.Value, normalized.Fingerprint);
            throw new NotSupportedException("No trusted local reader for this event contract and payload.");
        }

        return inboundEvent.Route switch
        {
            WorkflowEventRoute.Direct direct => await AcceptDirectAsync(
                direct.InstanceId, inboundEvent.EventContract, normalized, cancellationToken).ConfigureAwait(false),
            WorkflowEventRoute.Correlation correlation => await AcceptByCorrelationAsync(
                correlation.DefinitionId, inboundEvent.EventContract, normalized, cancellationToken).ConfigureAwait(false),
            WorkflowEventRoute.Subscriptions => await AcceptSubscriptionsAsync(
                inboundEvent, normalized, cancellationToken).ConfigureAwait(false),
            WorkflowEventRoute.DefinitionFanout fanout => await AcceptDefinitionFanoutAsync(
                fanout.DefinitionId,
                inboundEvent.EventContract,
                normalized,
                cancellationToken).ConfigureAwait(false),
            _ => await AcceptStartOrDeliverAsync(normalized, cancellationToken).ConfigureAwait(false)
        };
    }

    private async ValueTask<WorkflowEventAcceptanceResult> AcceptStartOrDeliverAsync(
        NormalizedDurableInboundEvent normalized,
        CancellationToken cancellationToken)
    {
        var route = normalized.Envelope.Route;
        var definitionId = route.DefinitionId ?? throw new InvalidOperationException(
            "A start-or-deliver route requires a definition identity.");
        var definitionVersion = route.DefinitionVersion ?? throw new InvalidOperationException(
            "A start-or-deliver route requires a definition version.");
        var startKey = route.StartIdempotencyKey ?? throw new InvalidOperationException(
            "A start-or-deliver route requires a start idempotency key.");
        var inputContentType = route.WorkflowInputContentType ?? throw new InvalidOperationException(
            "A start-or-deliver route requires a fixed-codec workflow input content type.");
        var inputPayload = route.WorkflowInputPayload ?? throw new InvalidOperationException(
            "A start-or-deliver route requires fixed-codec workflow input bytes.");
        var commit = await inboxStore.AcceptStartOrDeliverAsync(
            new InboxStartOrDeliverAcceptance(
                new InboxAcceptance(normalized.Envelope, normalized.Fingerprint, runtime.UtcNow),
                definitionId,
                definitionVersion,
                startKey,
                inputContentType,
                [.. inputPayload],
                DurableWorkflowInputFingerprint.Create(inputPayload)),
            cancellationToken).ConfigureAwait(false);
        var ownership = MapCommit(commit, startKey);
        if (ownership is WorkflowEventAcceptanceResult.Accepted or WorkflowEventAcceptanceResult.Duplicate)
        {
            await TryDeliverOwnedAsync(() => TryMaterializePendingStartAsync(
                normalized.Envelope,
                cancellationToken)).ConfigureAwait(false);
        }

        return ownership;
    }

    private async ValueTask<WorkflowEventAcceptanceResult> AcceptSubscriptionsAsync(
        WorkflowInboundEvent inbound, NormalizedDurableInboundEvent normalized, CancellationToken token)
    {
        var store = inboxStore as ISubscriptionInbox ??
            throw new NotSupportedException("The provider does not support subscriptions.");
        var commit = await store.AcceptSubscriptionsAsync(
            new InboxAcceptance(normalized.Envelope, normalized.Fingerprint, runtime.UtcNow),
            MaximumDefinitionFanoutTargets, token).ConfigureAwait(false);
        var result = MapCommit(commit);
        if (result is WorkflowEventAcceptanceResult.Accepted or WorkflowEventAcceptanceResult.Duplicate)
            await TryDeliverOwnedAsync(() => TryDeliverPreviouslyAcceptedAsync(
                inbound, normalized.Envelope, normalized.Envelope.CorrelationId, token)).ConfigureAwait(false);
        return result;
    }

    private async ValueTask<WorkflowEventAcceptanceResult> AcceptDefinitionFanoutAsync(
        DefinitionId definitionId,
        WorkflowEventContract eventContract,
        NormalizedDurableInboundEvent normalized,
        CancellationToken cancellationToken)
    {
        var commit = await inboxStore.AcceptDefinitionFanoutAsync(
            new InboxDefinitionFanoutAcceptance(
                new InboxAcceptance(
                    normalized.Envelope,
                    normalized.Fingerprint,
                    runtime.UtcNow),
                definitionId,
                MaximumDefinitionFanoutTargets),
            cancellationToken).ConfigureAwait(false);
        var ownership = MapCommit(commit);
        if (ownership is WorkflowEventAcceptanceResult.Accepted or WorkflowEventAcceptanceResult.Duplicate)
        {
            await TryDeliverOwnedAsync(async () => await TryDeliverFanoutTargetsAsync(
                await inboxStore.ListDefinitionFanoutTargetsAsync(normalized.Envelope.EventId, cancellationToken).ConfigureAwait(false),
                eventContract,
                normalized.Envelope.CorrelationId,
                cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        }

        return ownership;
    }

    private async ValueTask<WorkflowEventAcceptanceResult> AcceptByCorrelationAsync(
        DefinitionId definitionId,
        WorkflowEventContract eventContract,
        NormalizedDurableInboundEvent normalized,
        CancellationToken cancellationToken)
    {
        var matches = await projectionStore.FindActiveWaitsAsync(
            definitionId,
            eventContract.EventName,
            eventContract.Version,
            normalized.Envelope.CorrelationId,
            cancellationToken).ConfigureAwait(false);
        if (matches.Count == 0)
        {
            return await PersistAcceptanceAsync(normalized, cancellationToken).ConfigureAwait(false);
        }

        if (matches.Count > 1)
        {
            var prior = await inboxStore.GetByEventIdAsync(normalized.Envelope.EventId, cancellationToken).ConfigureAwait(false);
            if (prior.HasValue) return ClassifyExisting(prior.Value, normalized.Fingerprint);
            throw DurableContractAdapter.AmbiguousWait(
                definitionId, eventContract, normalized.Envelope.CorrelationId);
        }

        return await AcceptAndTryDeliverAsync(
            matches[0], eventContract, normalized, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WorkflowEventAcceptanceResult> AcceptDirectAsync(
        InstanceId instanceId,
        WorkflowEventContract eventContract,
        NormalizedDurableInboundEvent normalized,
        CancellationToken cancellationToken)
    {
        var projected = await projectionStore.GetAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (!projected.HasValue || IsTerminal(projected.Value.Status))
            // A previous owner can have accepted and finished during the projection read.
            return await PersistAcceptanceAsync(normalized, cancellationToken).ConfigureAwait(false);

        return await AcceptAndTryDeliverAsync(
            projected.Value, eventContract, normalized, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WorkflowEventAcceptanceResult> AcceptAndTryDeliverAsync(
        WorkflowProjectionSnapshot snapshot,
        WorkflowEventContract eventContract,
        NormalizedDurableInboundEvent normalized,
        CancellationToken cancellationToken)
    {
        var ownership = await PersistAcceptanceAsync(normalized, cancellationToken).ConfigureAwait(false);
        if (ownership is not WorkflowEventAcceptanceResult.Accepted &&
            ownership is not WorkflowEventAcceptanceResult.Duplicate)
        {
            return ownership;
        }

        if (!snapshot.ActiveWaits.Any(wait =>
                wait.Subscription is null && string.Equals(wait.EventName, eventContract.EventName.Value, StringComparison.Ordinal) &&
                wait.EventContractVersion == eventContract.Version.Value &&
                wait.CorrelationId.Equals(normalized.Envelope.CorrelationId)))
        {
            return ownership;
        }

        await TryDeliverOwnedAsync(() => TryDeliverPendingAsync(
                snapshot,
                eventContract,
                normalized.Envelope.CorrelationId,
                cancellationToken))
            .ConfigureAwait(false);
        return ownership;
    }

    private static async ValueTask TryDeliverOwnedAsync(Func<ValueTask> delivery)
    {
        try
        {
            await delivery().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Acceptance already established durable ownership. Inline delivery is only an
            // optimization after that boundary: provider failure, cancellation, or host loss
            // leaves the record Received and the definition-owning inbox pump retries it without
            // requiring broker redelivery.
        }
    }

    private async ValueTask TryDeliverPendingAsync(
        WorkflowProjectionSnapshot snapshot,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        CancellationToken cancellationToken,
        DurableSubscription? subscription = null)
    {
        var match = await inboxStore.GetMatchSnapshotAsync(
            subscription is not null ? new InboxMatchRequest(snapshot.InstanceId, snapshot.DefinitionId, subscription.Name) :
            new InboxMatchRequest(
                snapshot.InstanceId,
                snapshot.DefinitionId,
                eventContract.EventName,
                eventContract.Version,
                correlationId),
            cancellationToken).ConfigureAwait(false);
        if (match.PendingEvent?.Envelope is not { } pendingEnvelope ||
            match.PendingEvent.HandoffRetryNotBefore > runtime.UtcNow ||
            subscription is not null && (match.PendingEvent.BindingDigest != subscription.BindingDigest ||
                match.PendingEvent.Route?.Kind != InboxRouteKinds.SubscriptionTarget || !subscription.Matches(pendingEnvelope)))
        {
            return;
        }

        await runtime.RaiseFacadeEventAsync(
            snapshot.InstanceId,
            pendingEnvelope,
            cancellationToken,
            driveAfterAcceptance,
            match.PendingEvent.EnvelopeFingerprint,
            match).ConfigureAwait(false);
    }

    private async ValueTask TryDeliverPreviouslyAcceptedAsync(
        WorkflowInboundEvent inboundEvent,
        DurableEventEnvelope normalizedEnvelope,
        CorrelationId correlationId,
        CancellationToken cancellationToken)
    {
        WorkflowProjectionSnapshot? target = null;
        switch (inboundEvent.Route)
        {
            case WorkflowEventRoute.Direct direct:
            {
                var projected = await projectionStore.GetAsync(direct.InstanceId, cancellationToken)
                    .ConfigureAwait(false);
                if (projected.HasValue && !IsTerminal(projected.Value.Status))
                {
                    target = projected.Value;
                }

                break;
            }
            case WorkflowEventRoute.Correlation correlation:
            {
                var matches = await projectionStore.FindActiveWaitsAsync(
                    correlation.DefinitionId,
                    inboundEvent.EventContract.EventName,
                    inboundEvent.EventContract.Version,
                    correlationId,
                    cancellationToken).ConfigureAwait(false);
                if (matches.Count == 1)
                {
                    target = matches[0];
                }

                break;
            }
            case WorkflowEventRoute.Subscriptions:
            case WorkflowEventRoute.DefinitionFanout:
            {
                var targets = await inboxStore.ListDefinitionFanoutTargetsAsync(
                    inboundEvent.EventId,
                    cancellationToken).ConfigureAwait(false);
                await TryDeliverFanoutTargetsAsync(
                    targets,
                    inboundEvent.EventContract,
                    correlationId,
                    cancellationToken).ConfigureAwait(false);
                if (inboundEvent.Route is WorkflowEventRoute.Subscriptions { ReplyDefinitionId: { } reply })
                {
                    var matches = await projectionStore.FindActiveWaitsAsync(reply, inboundEvent.EventContract.EventName,
                        inboundEvent.EventContract.Version, correlationId, cancellationToken).ConfigureAwait(false);
                    if (matches.Count == 1)
                        await TryDeliverPendingAsync(matches[0], inboundEvent.EventContract, correlationId, cancellationToken)
                            .ConfigureAwait(false);
                }
                return;
            }
            default:
            {
                await TryMaterializePendingStartAsync(normalizedEnvelope, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }

        if (target is not null && target.ActiveWaits.Any(wait =>
                wait.Subscription is null && string.Equals(wait.EventName, inboundEvent.EventContract.EventName.Value, StringComparison.Ordinal) &&
                wait.EventContractVersion == inboundEvent.EventContract.Version.Value &&
                wait.CorrelationId.Equals(correlationId)))
        {
            await TryDeliverPendingAsync(
                target,
                inboundEvent.EventContract,
                correlationId,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask TryDeliverFanoutTargetsAsync(
        IReadOnlyList<InboxRecord> targets,
        WorkflowEventContract eventContract,
        CorrelationId correlationId,
        CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            if (target.State != InboxRecordState.Received || target.InstanceId is not { } targetId) continue;
            var projected = await projectionStore.GetAsync(targetId, cancellationToken).ConfigureAwait(false);
            if (!projected.HasValue || IsTerminal(projected.Value.Status)) continue;
            var active = projected.Value.ActiveWaits.FirstOrDefault(wait => wait.Subscription is { } shared
                ? target.Route?.Kind == InboxRouteKinds.SubscriptionTarget &&
                  shared.BindingDigest == target.BindingDigest &&
                  (shared.Correlation is null || shared.Correlation == correlationId.Value) &&
                  shared.Members.Any(m => m.EventName == eventContract.EventName.Value && m.Version == eventContract.Version.Value)
                : target.Route?.Kind == InboxRouteKinds.DefinitionFanoutTarget &&
                  wait.EventName == eventContract.EventName.Value && wait.EventContractVersion == eventContract.Version.Value &&
                  wait.CorrelationId.Equals(correlationId));
            if (active is null)
            {
                continue;
            }

            await TryDeliverPendingAsync(
                projected.Value,
                eventContract,
                correlationId,
                cancellationToken, active.Subscription).ConfigureAwait(false);
        }
    }

    private async ValueTask TryMaterializePendingStartAsync(
        DurableEventEnvelope envelope,
        CancellationToken cancellationToken)
    {
        var materialization = await runtime.TryMaterializePendingStartAsync(envelope, cancellationToken)
            .ConfigureAwait(false);
        if (materialization.Disposition != PendingStartMaterializationDisposition.Unresolvable)
        {
            return;
        }

        await inboxStore.MarkPoisonedAsync(
            envelope.EventId,
            InboxRecordState.Received,
            materialization.PoisonCode ?? DurableInboxPoisonCodes.StartIntentUnresolvable,
            materialization.PoisonDetail,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<WorkflowEventAcceptanceResult> PersistAcceptanceAsync(
        NormalizedDurableInboundEvent normalized,
        CancellationToken cancellationToken)
    {
        var commit = await inboxStore.AcceptAsync(
            new InboxAcceptance(
                normalized.Envelope,
                normalized.Fingerprint,
                runtime.UtcNow),
            cancellationToken).ConfigureAwait(false);
        return MapCommit(commit);
    }

    private static WorkflowEventAcceptanceResult MapCommit(
        InboxAcceptanceCommitResult commit,
        string? startIdempotencyKey = null)
    {
        return commit.Disposition switch
        {
            InboxAcceptanceCommitDisposition.Accepted => new WorkflowEventAcceptanceResult.Accepted(),
            InboxAcceptanceCommitDisposition.Duplicate => Duplicate(),
            InboxAcceptanceCommitDisposition.Conflict =>
                new WorkflowEventAcceptanceResult.Rejected(new WorkflowEventAcceptanceRejection.EventConflict()),
            InboxAcceptanceCommitDisposition.DirectInstanceNotFound =>
                new WorkflowEventAcceptanceResult.Rejected(
                    new WorkflowEventAcceptanceRejection.DirectInstanceNotFound()),
            InboxAcceptanceCommitDisposition.DirectInstanceTerminal =>
                new WorkflowEventAcceptanceResult.Rejected(
                    new WorkflowEventAcceptanceRejection.DirectInstanceTerminal()),
            InboxAcceptanceCommitDisposition.StartConflict when
                commit.StartConflict is { } conflict && startIdempotencyKey is not null =>
                new WorkflowEventAcceptanceResult.Rejected(
                    new WorkflowEventAcceptanceRejection.StartConflict(
                        DurableContractAdapter.PendingStartIdempotencyConflict(
                            StartIdempotencyKey.Create(startIdempotencyKey),
                            conflict))),
            InboxAcceptanceCommitDisposition.FanoutLimitExceeded =>
                new WorkflowEventAcceptanceResult.Rejected(
                    new WorkflowEventAcceptanceRejection.FanoutLimitExceeded()),
            _ => throw new ArgumentOutOfRangeException(nameof(commit), commit.Disposition, "Unknown inbox acceptance result.")
        };
    }

    private static WorkflowEventAcceptanceResult ClassifyExisting(InboxRecord existing, string fingerprint) =>
        string.Equals(existing.EnvelopeFingerprint, fingerprint, StringComparison.Ordinal)
            ? Duplicate()
            : new WorkflowEventAcceptanceResult.Rejected(new WorkflowEventAcceptanceRejection.EventConflict());

    // Both a prior lookup and a competing provider commit can establish
    // duplicate ownership, before any attempt at inline delivery.
    private static WorkflowEventAcceptanceResult Duplicate()
    {
        OrcaCoreDurableDiagnostics.RecordInboxDuplicate();
        return new WorkflowEventAcceptanceResult.Duplicate();
    }

    private static bool IsTerminal(WorkflowInstanceStatus status) =>
        status is WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Failed or
            WorkflowInstanceStatus.TimedOut or WorkflowInstanceStatus.Cancelled or
            WorkflowInstanceStatus.Terminated;
}
