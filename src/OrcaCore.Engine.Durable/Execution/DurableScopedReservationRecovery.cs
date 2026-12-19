using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.ResourceGovernance;

namespace OrcaCore.Engine.Durable.Execution;

// Serialized by the governance partition alongside acquire, promotion and release.
internal interface IScopedReservationCloser
{
    Task<bool> CancelQueuedAsync(ResourcePoolReleaseRequest request, LeaseProtectionToken token, CancellationToken cancellationToken);
    Task CloseAsync(ResourcePoolReleaseRequest request, LeaseProtectionToken token, CancellationToken cancellationToken);
}

internal static class DurableScopedReservationRecovery
{
    internal static bool IsTerminal(CheckpointWrite checkpoint) => checkpoint.Status is
        WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Failed or WorkflowInstanceStatus.Cancelled or
        WorkflowInstanceStatus.Terminated or WorkflowInstanceStatus.TimedOut;

    // A stopped owner can no longer activate its pending lease. Governance is authoritative
    // about whether it had already reserved capacity when the owner stopped.
    internal static async Task<StreamVersion> SettleAsync(IWorkflowEventStore events, IResourcePoolStore pools,
        CheckpointWrite checkpoint, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var version = checkpoint.StreamVersion;
        if (pools is not IScopedReservationCloser closer || checkpoint.ContentType != DurableExecutionEnvelopeV2.ContentType)
            return version;

        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        foreach (var obligation in envelope.OwnedObligations)
        {
            if (obligation.ProtectionToken is null || obligation.HolderKey is null ||
                obligation.Kind != DurableOwnedObligationKind.Resource ||
                obligation.LeasePhase is not (nameof(DurableLeaseObligationPhase.Queued) or nameof(DurableLeaseObligationPhase.PendingCommit)))
                continue;
            if (!IsTerminal(checkpoint) && envelope.Fibers.Any(f => f.FiberId == obligation.FiberId &&
                    f.Phase is not (DurableFiberPhase.Completed or DurableFiberPhase.Failed or DurableFiberPhase.Cancelled)))
                continue;

            var token = LeaseProtectionToken.Parse(obligation.ProtectionToken);
            await CloseAsync(closer, checkpoint.InstanceId, obligation.HolderKey, token, now, cancellationToken).ConfigureAwait(false);
            var receipt = (await pools.GetReleaseEvidenceAsync(token, cancellationToken).ConfigureAwait(false)).Value;
            if (!receipt.HolderInstanceId.Equals(checkpoint.InstanceId) || receipt.HolderKey != obligation.HolderKey)
                throw new InvalidOperationException("Lease closure receipt identifies another occurrence.");

            var closed = obligation with
            {
                LeasePhase = receipt.ReleasedTickets.Count == 0
                    ? nameof(DurableLeaseObligationPhase.CancelledBeforeGrant)
                    : nameof(DurableLeaseObligationPhase.Released),
                LeaseTickets = receipt.ReleasedTickets.Select(ticket => new DurableLeaseTicketState
                {
                    TicketId = ticket.TicketId.ToString("N"), PoolName = ticket.PoolName, Units = ticket.Count,
                    ProviderGeneration = ticket.ProviderGeneration, ReviewDeadline = ticket.ReviewDeadline,
                    ReviewMarked = ticket.ReviewMarked
                }).ToArray()
            };
            var updated = envelope with
            {
                OwnedObligations = envelope.OwnedObligations.Select(o => o.ObligationId == closed.ObligationId ? closed : o).ToArray()
            };
            var aggregate = await new DurableAggregateLoader(events).LoadAsync(checkpoint.InstanceId, cancellationToken).ConfigureAwait(false);
            if (aggregate.StreamVersion != version) return aggregate.StreamVersion;
            var tail = await events.LoadTailAsync(new WorkflowStreamId(checkpoint.InstanceId), StreamVersion.Empty, cancellationToken)
                .ConfigureAwait(false);
            var published = tail.OfType<WorkflowResourcePoolReleasedEvent>().Any(e => e.HolderKey == obligation.HolderKey &&
                e.Tickets.Select(t => (t.TicketId, t.ProviderGeneration)).ToHashSet().SetEquals(
                    receipt.ReleasedTickets.Select(t => (t.TicketId, t.ProviderGeneration))));
            var commandId = CommandId.New();
            var decision = aggregate.DecideLeaseStopConfirmed(new DurableLeaseStopConfirmedCommand(
                commandId, checkpoint.InstanceId, now, obligation.HolderKey, updated)
            {
                CompensatedRelease = published ? null : new WorkflowResourcePoolReleasedEvent
                {
                    EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = checkpoint.InstanceId,
                    CommandId = commandId, CausationId = DurableWorkflowAggregate.ToCausationId(commandId), OccurredAt = now,
                    ParentInstanceId = aggregate.ParentInstanceId, RootInstanceId = aggregate.RootInstanceId ?? checkpoint.InstanceId,
                    HolderKey = obligation.HolderKey, FiberId = new FiberId(obligation.FiberId),
                    ScopeId = obligation.ScopeId is null ? null : new ScopeId(obligation.ScopeId), Tickets = receipt.ReleasedTickets
                }
            });
            var batch = new DurableCommitMaterializer().CreateBatch(checkpoint.InstanceId, version, decision, aggregate, null);
            var result = await events.AppendAsync(batch, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                var current = await new DurableAggregateLoader(events).LoadAsync(checkpoint.InstanceId, cancellationToken).ConfigureAwait(false);
                if (current.StreamVersion != version) return current.StreamVersion;
                throw new InvalidOperationException(result.Error.Message);
            }
            version = result.Value.NewVersion;
            envelope = updated;
        }
        return version;
    }

    internal static async Task CloseAsync(IScopedReservationCloser closer, InstanceId instance, string holder,
        LeaseProtectionToken token, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var request = new ResourcePoolReleaseRequest(instance, holder, now);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await closer.CloseAsync(request, token, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch when (attempt < 3 && !cancellationToken.IsCancellationRequested)
            {
                await Task.Yield();
            }
        }
    }

    internal static AcquireResourcePoolCommand CreateAdoptionCommand(DurableResourceLeaseOwner owner,
        DurableOwnedObligationState lease, DurableCheckpointPayload envelope, StreamVersion version, DateTimeOffset now) => new()
    {
        CommandId = CommandId.New(),
        InstanceId = owner.InstanceId,
        RequestedAt = now,
        HolderKey = owner.HolderKey,
        LeaseProtectionToken = owner.ProtectionToken,
        LeaseObligationId = owner.ObligationId,
        LeaseGeneration = owner.Generation,
        LeaseFiberOccurrence = owner.FiberOccurrence,
        LeaseScopeOccurrence = owner.ScopeOccurrence,
        Requirements = lease.LeaseRequirements,
        WaitId = WaitId.Parse(owner.ObligationId),
        WaitSequence = lease.RegistrationSequence,
        FiberId = new FiberId(owner.FiberOccurrence),
        ScopeId = lease.ScopeId is null ? null : new ScopeId(lease.ScopeId),
        Envelope = envelope,
        ExpectedStreamVersion = version
    };

    internal static async Task AdoptPromotionAsync(IWorkflowEventStore events, DurableCommandProcessor processor,
        DurableResourceLeaseOwner promoted, TimeProvider clock, CancellationToken cancellationToken)
    {
        var current = await events.LoadCheckpointAsync(promoted.InstanceId, cancellationToken).ConfigureAwait(false);
        if (!current.HasValue || current.Value.ContentType != DurableExecutionEnvelopeV2.ContentType ||
            current.Value.Status != WorkflowInstanceStatus.Waiting) return;

        var checkpoint = current.Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var lease = envelope.OwnedObligations.SingleOrDefault(o => o.ObligationId == promoted.ObligationId);
        if (!envelope.InstanceId.Equals(promoted.InstanceId) || lease is null || !IsPendingReservation(lease) ||
            ReadOwner(checkpoint, envelope, lease) != promoted) return;

        await TryAdoptAsync(checkpoint, envelope, lease, promoted, processor, clock, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsPendingReservation(DurableOwnedObligationState obligation) =>
        obligation.Kind == DurableOwnedObligationKind.Resource && obligation.ProtectionToken is not null &&
        obligation.HolderKey is not null &&
        obligation.LeasePhase is (nameof(DurableLeaseObligationPhase.Queued) or nameof(DurableLeaseObligationPhase.PendingCommit));

    private static DurableResourceLeaseOwner ReadOwner(CheckpointWrite checkpoint, DurableExecutionEnvelopeV2 envelope,
        DurableOwnedObligationState obligation) =>
        new(checkpoint.InstanceId, checked((int)envelope.ContinueAsNewGeneration), obligation.ObligationId,
            obligation.FiberId, obligation.ScopeId ?? "root", obligation.HolderKey!, obligation.ProtectionToken!);

    private static async Task<bool> TryAdoptAsync(CheckpointWrite checkpoint, DurableExecutionEnvelopeV2 envelope,
        DurableOwnedObligationState lease, DurableResourceLeaseOwner owner, DurableCommandProcessor processor,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (envelope.WorkflowDeadline is { } observedDeadline && observedDeadline <= clock.GetUtcNow() ||
            !checkpoint.RuntimeState.ActiveWaits.Any(wait => wait.WaitId.Equals(WaitId.Parse(lease.ObligationId))) ||
            !await processor.HasReservationToRecoverAsync(owner, lease.LeaseRequirements, cancellationToken)
                .ConfigureAwait(false)) return false;

        var now = clock.GetUtcNow();
        if (envelope.WorkflowDeadline is { } deadline && deadline <= now) return false;

        // A winning adoption writes the ordinary durable continuation. The same W/G fences
        // apply to an operational sweep, a promotion hint, and a competing workflow drive.
        await processor.ProcessAsync(CreateAdoptionCommand(owner, lease, new DurableCheckpointPayload
        {
            ContentType = checkpoint.ContentType,
            Payload = checkpoint.Payload
        }, checkpoint.StreamVersion, now), cancellationToken).ConfigureAwait(false);
        return true;
    }

    internal static async Task SweepAsync(IWorkflowEventStore events, IWorkflowProjectionStore projections,
        IResourcePoolStore pools, DurableCommandProcessor processor, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (pools is not IScopedReservationCloser closer) return;
        var configured = await pools.ListPoolsAsync(cancellationToken).ConfigureAwait(false);
        if (configured.Count == 0) return;
        var granted = configured.SelectMany(pool => pool.HeldTickets)
            .Select(ticket => (ticket.HolderInstanceId, ticket.HolderKey)).ToHashSet();
        var outstanding = granted.Concat(configured.SelectMany(pool => pool.QueuedWaiters)
            .Select(waiter => (waiter.HolderInstanceId, waiter.HolderKey))).ToHashSet();
        // Start from workflows as well as pool owners: a close can precede the first reservation.
        foreach (var workflow in await projections.ListLeaseRecoveryCandidatesAsync(cancellationToken).ConfigureAwait(false))
        {
            var current = await events.LoadCheckpointAsync(workflow.InstanceId, cancellationToken).ConfigureAwait(false);
            if (!current.HasValue || current.Value.ContentType != DurableExecutionEnvelopeV2.ContentType) continue;
            var checkpoint = current.Value;
            await SettleAsync(events, pools, checkpoint, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            foreach (var obligation in envelope.OwnedObligations)
            {
                if (obligation.Kind != DurableOwnedObligationKind.Resource || obligation.ProtectionToken is null ||
                    obligation.HolderKey is null) continue;
                if (obligation.LeasePhase is (nameof(DurableLeaseObligationPhase.Released) or nameof(DurableLeaseObligationPhase.CancelledBeforeGrant)) &&
                    outstanding.Contains((workflow.InstanceId, obligation.HolderKey)))
                    await CloseAsync(closer, workflow.InstanceId, obligation.HolderKey, LeaseProtectionToken.Parse(obligation.ProtectionToken),
                        clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);

            }

            if (checkpoint.Status != WorkflowInstanceStatus.Waiting ||
                envelope.WorkflowDeadline is { } observedDeadline && observedDeadline <= clock.GetUtcNow()) continue;

            foreach (var obligation in envelope.OwnedObligations)
            {
                if (!IsPendingReservation(obligation) ||
                    !granted.Contains((workflow.InstanceId, obligation.HolderKey!))) continue;

                var owner = ReadOwner(checkpoint, envelope, obligation);
                if (await TryAdoptAsync(checkpoint, envelope, obligation, owner, processor, clock, cancellationToken)
                        .ConfigureAwait(false)) break;
            }
        }
    }
}
