using AwesomeAssertions;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Hosting.Tests;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Driver;
using Xunit;

namespace OrcaCore.ProviderCertification;

// The caller must supply separately constructed stores for the same database/schema.
public static class RuntimePositionCertification
{
    public static async Task PositionOnlyCommitRejectsASecondHostAtTheOldVersion(
        IWorkflowEventStore store, IWorkflowEventStore otherStore, bool fiberFailure)
    {
        Assert.NotSame(store, otherStore);
        var first = new DurableCommandProcessor(store);
        var second = new DurableCommandProcessor(otherStore);
        var runtime = new DurableWorkflowRuntime(first, new DurableDefinitionRegistry(), TimeProvider.System);
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(v => new State(v)).Delay(TimeSpan.FromDays(1)).End().Build();
        runtime.RegisterDefinition(definition);
        var start = await runtime.StartOrGetAsync<string, State>("position-version", definition.DefinitionId,
            definition.DefinitionVersion, "value", TestContext.Current.CancellationToken);
        var checkpoint = (await store.LoadCheckpointAsync(start.InstanceId, TestContext.Current.CancellationToken)).Value;
        var parent = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var root = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var marker = new WorkflowExecutionPositionChangedEvent
        {
            EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = start.InstanceId,
            CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = DateTimeOffset.UtcNow,
            ParentInstanceId = parent, RootInstanceId = root
        };
        var withLineage = checkpoint with
        {
            StreamVersion = checkpoint.StreamVersion.Next(), ParentInstanceId = parent, RootInstanceId = root
        };
        Assert.True((await InstanceOwnerTests.AppendFixtureAsync(store, new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(start.InstanceId), ExpectedVersion = checkpoint.StreamVersion,
            Events = [marker], Checkpoint = withLineage
        }, TestContext.Current.CancellationToken)).IsSuccess);
        checkpoint = (await otherStore.LoadCheckpointAsync(start.InstanceId, TestContext.Current.CancellationToken)).Value;
        Assert.Equal(parent, checkpoint.ParentInstanceId);
        Assert.Equal(root, checkpoint.RootInstanceId);
        var oldEnvelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        DurableCheckpointPayload envelope = oldEnvelope with
        {
            Fibers = oldEnvelope.Fibers.Select(fiber => fiber with { QuantumRotationCount = fiber.QuantumRotationCount + 1 }).ToArray()
        };
        var commandId = new CommandId(Guid.NewGuid());
        var accepted = fiberFailure
            ? await first.ProcessAsync(new DurableFiberFailedCommand(commandId, start.InstanceId, DateTimeOffset.UtcNow,
                "root/position", "failed branch", envelope) { ExpectedStreamVersion = checkpoint.StreamVersion }, TestContext.Current.CancellationToken)
            : await first.ProcessAsync(new DurableYieldCommand(commandId, start.InstanceId, DateTimeOffset.UtcNow,
                "root/position", envelope) { ExpectedStreamVersion = checkpoint.StreamVersion }, TestContext.Current.CancellationToken);
        Assert.Equal(DurableCommandOutcome.Committed, accepted.Outcome);
        var current = (await otherStore.LoadCheckpointAsync(start.InstanceId, TestContext.Current.CancellationToken)).Value;
        Assert.True(current.StreamVersion.Value > checkpoint.StreamVersion.Value);
        Assert.Equal(envelope.Payload, current.Payload);
        var stale = await second.ProcessAsync(new DurableYieldCommand(new CommandId(Guid.NewGuid()),
            start.InstanceId, DateTimeOffset.UtcNow, "root/stale", oldEnvelope)
            { ExpectedStreamVersion = checkpoint.StreamVersion }, TestContext.Current.CancellationToken);
        Assert.Equal(DurableCommandOutcome.Conflict, stale.Outcome);
        var winner = (await otherStore.LoadCheckpointAsync(start.InstanceId, TestContext.Current.CancellationToken)).Value;
        Assert.Equal(current.StreamVersion, winner.StreamVersion);
        Assert.Equal(envelope.Payload, winner.Payload);
        Assert.Equal(parent, winner.ParentInstanceId);
        Assert.Equal(root, winner.RootInstanceId);
        var tail = await otherStore.LoadTailAsync(new WorkflowStreamId(start.InstanceId), checkpoint.StreamVersion,
            TestContext.Current.CancellationToken);
        var committed = Assert.IsType<WorkflowExecutionPositionChangedEvent>(Assert.Single(tail));
        Assert.Equal(parent, committed.ParentInstanceId);
        Assert.Equal(root, committed.RootInstanceId);
    }

    public static async Task InterleavedCheckpointLoadMustNotCommitPublishTwice(
        IWorkflowEventStore store, IWorkflowEventStore otherStore, IWorkflowOutboxStore outbox, bool afterTail)
    {
        Assert.NotSame(store, otherStore);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); var token = deadline.Token;
        var publishedAt = new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var clock = new Clock(publishedAt);
        var outgoing = WorkflowEventContract<PublishedPayload>.Create(EventName.Create("review-published"), new EventContractVersion(3));
        var incoming = WorkflowEventContract.Create(EventName.Create("review-approved"), new EventContractVersion(2));
        var correlation = CorrelationId.Create("review-race");
        var definition = Workflow.Durable<State>(DefinitionId.New(), new DefinitionVersion(4))
            .Init<string>(v => new State(v)).Wait(incoming, _ => correlation)
            .Publish(outgoing, _ => correlation, state => new PublishedPayload(state.Value.Value))
            .Delay(TimeSpan.FromDays(1)).End().Build();
        DurableWorkflowRuntime Runtime(IWorkflowEventStore port, IWorkflowProjectionStore projection)
        {
            var commands = new DurableCommandRuntime(port)
            {
                AuthorityPort = Assert.IsAssignableFrom<IInstanceAuthorityStore>(projection)
            };
            var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(commands), new DurableDefinitionRegistry(), clock, projectionStore: projection);
            runtime.RegisterDefinition(definition); return runtime;
        }
        var seed = Runtime(store, (IWorkflowProjectionStore)store);
        var started = await seed.StartOrGetAsync<string, State>(Guid.NewGuid().ToString(), definition.DefinitionId, definition.DefinitionVersion, "value", token);
        var id = started.InstanceId; var stream = new WorkflowStreamId(id);
        var blocked = (await store.LoadCheckpointAsync(id, token)).Value;
        var waiting = await new DurableAggregateLoader(store).LoadAsync(id, token);
        var wait = waiting.WaitState.ActiveWaits.Should().ContainSingle().Which;
        var eventId = EventId.Create(Guid.NewGuid().ToString()); var upstream = EventId.Create(Guid.NewGuid().ToString());
        var ingress = new DurableWorkflowEventIngressCore(seed, (IWorkflowProjectionStore)store, (IWorkflowInboxStore)store, driveAfterAcceptance: false);
        (await ingress.AcceptAsync(WorkflowInboundEvent.Create(incoming, eventId, correlation, upstream, publishedAt.AddMinutes(-1), new WorkflowEventRoute.Direct(id)), token))
            .Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        var pending = await new DurableAggregateLoader(store).LoadAsync(id, token);
        pending.WaitState.ActiveWaits.Should().BeEmpty(); pending.WaitState.PendingResumes.Should().ContainSingle().Which.MatchedEventId.Should().Be(eventId);
        (await store.LoadCheckpointAsync(id, token)).Value.StreamVersion.Should().Be(blocked.StreamVersion);
        var winnerPort = new WinnerStore(otherStore) { Inner = otherStore };
        var other = Runtime(winnerPort, (IWorkflowProjectionStore)otherStore);
        CheckpointWrite? successor = null; DurableWorkflowAggregate? successorAggregate = null; WorkflowProjectionSnapshot? successorProjection = null;
        var wrapped = new InterleavingStore(store, async instance =>
        {
            // B cannot advance while A holds its read. Prove exclusion, expire A
            // at the provider, then complete the original interleaving under B.
            await other.DriveAsync(instance, token);
            Assert.Null(winnerPort.Winner);
            await InstanceOwnerTests.ExpireOwnerAsync(store, instance, token);
            await other.DriveAsync(instance, token);
            successor = (await otherStore.LoadCheckpointAsync(instance, token)).Value;
            successorAggregate = await new DurableAggregateLoader(otherStore).LoadAsync(instance, token);
            var projection = (await ((IWorkflowProjectionStore)otherStore).GetAsync(instance, token)).Value;
            successorProjection = projection with { ActiveWaits = projection.ActiveWaits.ToArray() };
        }) { AdvanceAfterTail = afterTail };
        var runtimeA = Runtime(wrapped, (IWorkflowProjectionStore)store);
        await runtimeA.DriveAsync(id, token);
        wrapped.Interleavings.Should().Be(1); successor.Should().NotBeNull(); successorAggregate.Should().NotBeNull();
        var observedCheckpoint = wrapped.CapturedCheckpoint!; var observedTail = wrapped.CapturedTail!;
        observedCheckpoint.StreamVersion.Should().Be(blocked.StreamVersion); observedCheckpoint.Payload.Should().Equal(blocked.Payload);
        observedTail.Should().NotBeEmpty(); observedTail[0].Should().BeOfType<WorkflowWaitMatchedEvent>().Which.MatchedEventId.Should().Be(eventId);
        winnerPort.Winner.Should().NotBeNull("[D05.atomic-outbox] successful publication progression must contain its external outbox row"); var publication = winnerPort.Winner!;
        var publicationFact = publication.Events.OfType<WorkflowStepCompletedEvent>().Should().ContainSingle().Which;
        if (afterTail) observedTail.OfType<WorkflowStepCompletedEvent>().Should().BeEmpty();
        else observedTail.OfType<WorkflowStepCompletedEvent>().Should().Contain(e => e.EventId.Equals(publicationFact.EventId));
        // Exercise the production classifier on the ACTUAL captured pair. A later CAS
        // fallback cannot hide a first-wake-only classification shortcut from this oracle.
        var capturedPair = new InterleavingStore(store, _ => Task.CompletedTask)
        { ForcedCheckpoint = observedCheckpoint, ForcedTail = observedTail };
        var classification = await new DurableAggregateLoader(capturedPair).LoadExecutionStateAsync(id, token);
        classification.NeedsPositionReload.Should().Be(!afterTail, "[D05.whole-tail] all captured tail facts govern envelope reconstruction");
        var consumed = publication.Events.OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle().Which;
        consumed.WaitId.Should().Be(wait.WaitId); consumed.CommandId.Should().Be(publicationFact.CommandId);
        if (!afterTail)
        {
            classification.EventRequiringReload.Should().BeOfType<WorkflowResumeConsumedEvent>().Which.EventId.Should().Be(consumed.EventId);
            observedTail.Select(e => e.EventId).Should().ContainInOrder(observedTail[0].EventId, consumed.EventId, publicationFact.EventId);
        }
        var publicationCheckpoint = publication.Checkpoint!;
        publicationCheckpoint.StreamVersion.Value.Should().Be(publication.ExpectedVersion.Value + publication.Events.Count);
        publicationCheckpoint.StreamVersion.Should().Be(winnerPort.StoredCheckpoint!.StreamVersion);
        publicationCheckpoint.Payload.Should().Equal(winnerPort.StoredCheckpoint.Payload);
        publicationCheckpoint.LastStepPath.Should().Be(publicationFact.StepPath);
        publicationCheckpoint.RuntimeState.ActiveWaits.Should().BeEmpty(); publicationCheckpoint.RuntimeState.PendingResumes.Should().BeEmpty();
        var publicationEnvelope = DurableExecutionEnvelopeV2.Deserialize(publicationCheckpoint.Payload);
        publicationEnvelope.Fibers.Should().ContainSingle().Which.Phase.Should().Be(DurableFiberPhase.Runnable);
        publicationEnvelope.Fibers.Should().OnlyContain(f => f.ResumeFromWaitId == null);
        publicationEnvelope.OwnedObligations.Should().NotContain(o => o.Kind == DurableOwnedObligationKind.Wait || o.Kind == DurableOwnedObligationKind.PendingResume);
        var row = publication.OutboxRecords.Should().ContainSingle(r => r.Kind == OutboxKinds.WorkflowEvent).Which;
        var published = (await outbox.ClaimAsync(new OutboxClaimRequest(100, publishedAt, TimeSpan.FromMinutes(1))
        { KindSelector = OutboxKindSelector.Including(OutboxKinds.WorkflowEvent) }, token)).Should().ContainSingle().Which;
        published.OutboxRecordId.Should().Be(row.OutboxRecordId, "[D05.winner.identity] competing host cannot replace the committed outbound row");
        published.Payload.Should().Equal(row.Payload, "[D05.winner.bytes] claim retains the exact successful publication bytes");
        var value = DurableWorkflowOutboundEventCodec.Decode(published.Payload);
        value.EventName.Should().Be(outgoing.EventName.Value); value.EventContractVersion.Should().Be(3);
        value.PayloadTypeName.Should().Be(typeof(PublishedPayload).AssemblyQualifiedName); value.PayloadSchemaIdentity.Should().Be(typeof(PublishedPayload).AssemblyQualifiedName);
        global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.WorkflowOutboundEvent(value, outgoing).GetPayload(outgoing).Should().Be(new PublishedPayload("value"));
        value.CorrelationId.Should().Be(correlation.Value); value.CausationEventId.Should().Be(eventId.Value, "[D05.causation] publication follows the consumed event E, not its upstream cause C");
        value.CausationEventId.Should().NotBe(upstream.Value); value.OccurredAt.Should().Be(publishedAt);
        value.OriginInstanceId.Should().Be(id.Value.ToString()); value.OriginDefinitionId.Should().Be(definition.DefinitionId.Value.ToString()); value.OriginDefinitionVersion.Should().Be(4);
        Guid.TryParse(value.EventId, out var outboundId).Should().BeTrue(); outboundId.Should().NotBe(Guid.Empty);
        var checkpoint = (await store.LoadCheckpointAsync(id, token)).Value;
        checkpoint.StreamVersion.Should().Be(successor!.StreamVersion); checkpoint.Payload.Should().Equal(successor.Payload, "[D05.successor] stale replay preserves successor checkpoint bytes");
        var loaded = await new DurableAggregateLoader(store).LoadExecutionStateAsync(id, token);
        loaded.NeedsPositionReload.Should().BeFalse(); loaded.Aggregate.IsTerminal.Should().BeFalse(); loaded.Aggregate.StreamVersion.Should().Be(successorAggregate!.StreamVersion);
        loaded.Aggregate.WaitState.ActiveWaits.Should().BeEmpty(); loaded.Aggregate.WaitState.PendingResumes.Should().BeEmpty();
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var successorTimer = checkpoint.RuntimeState.ActiveTimers.Should().ContainSingle().Which;
        successorTimer.FireAt.Should().Be(publishedAt.AddDays(1)); successorTimer.RegisteredAt.Should().Be(publishedAt);
        var obligation = envelope.OwnedObligations.Should().ContainSingle().Which;
        obligation.Kind.Should().Be(DurableOwnedObligationKind.Timer); obligation.ObligationId.Should().Be(successorTimer.TimerId.ToString());
        var blockedFiber = envelope.Fibers.Should().ContainSingle().Which;
        blockedFiber.Phase.Should().Be(DurableFiberPhase.Blocked); blockedFiber.Blocked!.Reason.Should().Be(DurableFiberBlockedReason.Timer);
        blockedFiber.Blocked.ObligationId.Should().Be(obligation.ObligationId); obligation.FiberId.Should().Be(blockedFiber.FiberId);
        envelope.Fibers.Should().OnlyContain(f => f.ResumeFromWaitId == null);
        checkpoint.RuntimeState.ActiveTimers.Should().ContainSingle().Which.TimerId.Should().Be(successor.RuntimeState.ActiveTimers.Single().TimerId);
        var facts = await store.LoadTailAsync(stream, StreamVersion.Empty, token);
        var storedFact = facts.OfType<WorkflowStepCompletedEvent>().Where(e => e.StepPath == publicationFact.StepPath).Should().ContainSingle().Which;
        storedFact.EventId.Should().Be(publicationFact.EventId); storedFact.CommandId.Should().Be(publicationFact.CommandId);
        facts.OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle().Which.EventId.Should().Be(consumed.EventId);
        facts.Select(e => e.EventId).Should().ContainInOrder(observedTail.Select(e => e.EventId));
        var projection = (await ((IWorkflowProjectionStore)store).GetAsync(id, token)).Value;
        projection.Should().BeEquivalentTo(successorProjection, "[D05.projection] cold reload retains B's committed post-delay projection");
        projection.Status.Should().Be(loaded.Aggregate.Status); projection.StreamVersion.Should().Be(loaded.Aggregate.StreamVersion.Value); projection.ActiveWaits.Should().BeEmpty();
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    private sealed record PublishedPayload(string Value);
    private sealed class WinnerStore(IWorkflowEventStore store) : DagEventStoreProbe, IWorkflowStartIdempotencyStore
    {
        internal ProviderCommitBatch? Winner { get; private set; }
        internal CheckpointWrite? StoredCheckpoint { get; private set; }
        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var candidate = batch with
            {
                Events = batch.Events.ToArray(),
                OutboxRecords = batch.OutboxRecords.Select(r => r with { Payload = r.Payload.ToArray() }).ToArray(),
                Checkpoint = batch.Checkpoint is { } c ? c with { Payload = c.Payload.ToArray() } : null
            };
            var result = await store.AppendAsync(batch, token);
            if (result.IsSuccess && candidate.Events.Any(e => e is WorkflowStepCompletedEvent))
            {
                Winner.Should().BeNull(); Winner = candidate;
                var stored = (await store.LoadCheckpointAsync(batch.StreamId.InstanceId, token)).Value;
                StoredCheckpoint = stored with { Payload = stored.Payload.ToArray() };
            }
            return result;
        }
        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) => ((IWorkflowStartIdempotencyStore)store).GetStartedAsync(key, token);
    }

    public sealed record State(string Value);

    private sealed class InterleavingStore(
        IWorkflowEventStore inner,
        Func<InstanceId, Task> advanceOtherHost) : IWorkflowEventStore, IWorkflowStartIdempotencyStore
    {
        internal bool AdvanceAfterTail { get; init; }
        internal int Interleavings { get; private set; }
        public Task<Option<DagRunCheckpointV1>> LoadDagRunCheckpointAsync(
            WorkflowStreamId streamId, CancellationToken cancellationToken) =>
            inner.LoadDagRunCheckpointAsync(streamId, cancellationToken);

        public Task<Option<DagRunDiscoveryV1>> GetDagRunByStartKeyAsync(
            DagRunStartKeyV1 startKey, CancellationToken cancellationToken) =>
            inner.GetDagRunByStartKeyAsync(startKey, cancellationToken);

        public Task<IReadOnlyList<DagRunRecordV1>> LoadDagRunTailAsync(
            WorkflowStreamId streamId, StreamVersion afterVersion, CancellationToken cancellationToken) =>
            inner.LoadDagRunTailAsync(streamId, afterVersion, cancellationToken);

        public Task<DagRunLeaseResultV1> AcquireDagRunLeaseAsync(
            DagRunLeaseRequestV1 request, CancellationToken cancellationToken) =>
            inner.AcquireDagRunLeaseAsync(request, cancellationToken);

        public Task<DagRunLeaseResultV1> RenewDagRunLeaseAsync(
            DagRunLeaseRequestV1 request, CancellationToken cancellationToken) =>
            inner.RenewDagRunLeaseAsync(request, cancellationToken);

        public Task<DagRunLeaseResultV1> ReleaseDagRunLeaseAsync(
            DagRunFenceV1 fence, CancellationToken cancellationToken) =>
            inner.ReleaseDagRunLeaseAsync(fence, cancellationToken);

        public Task CancelDagRunLeaseRequestAsync(
            Guid runId, Guid ownerId, Guid requestId, CancellationToken cancellationToken) =>
            inner.CancelDagRunLeaseRequestAsync(runId, ownerId, requestId, cancellationToken);

        public Task<IReadOnlyList<DagRunDiscoveryV1>> ListRecoverableDagRunsAsync(
            DagRunDiscoveryRequestV1 request, CancellationToken cancellationToken) =>
            inner.ListRecoverableDagRunsAsync(request, cancellationToken);

        public Task<DagRunSubscribeResultV1> SubscribeDagRunAsync(
            DagRunSubscriptionV1 subscription, CancellationToken cancellationToken) =>
            inner.SubscribeDagRunAsync(subscription, cancellationToken);

        public Task UnsubscribeDagRunAsync(Guid subscriptionId, Guid recipientHostId,
            CancellationToken cancellationToken) =>
            inner.UnsubscribeDagRunAsync(subscriptionId, recipientHostId, cancellationToken);

        public Task<int> PruneExpiredDagRunObserversAsync(
            int maxCount, CancellationToken cancellationToken) =>
            inner.PruneExpiredDagRunObserversAsync(maxCount, cancellationToken);

        internal CheckpointWrite? ForcedCheckpoint { get; init; }
        internal IReadOnlyList<global::OrcaCore.Abstractions.Durable.WorkflowEvent>? ForcedTail { get; init; }
        internal CheckpointWrite? CapturedCheckpoint { get; private set; }
        internal IReadOnlyList<global::OrcaCore.Abstractions.Durable.WorkflowEvent>? CapturedTail { get; private set; }
        private int armed = 1;
        public async Task<Option<CheckpointWrite>> LoadCheckpointAsync(InstanceId instanceId, CancellationToken cancellationToken)
        {
            if (ForcedCheckpoint is { } forced) return Option<CheckpointWrite>.Some(forced);
            var captured = await inner.LoadCheckpointAsync(instanceId, cancellationToken);
            if (CapturedCheckpoint is null && captured.HasValue) CapturedCheckpoint = captured.Value with { Payload = captured.Value.Payload.ToArray() };
            if (!AdvanceAfterTail && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Interleavings++;
                await advanceOtherHost(instanceId);
            }
            return captured;
        }
        public Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken cancellationToken) =>
            inner.AppendAsync(batch, cancellationToken);
        public async Task<IReadOnlyList<global::OrcaCore.Abstractions.Durable.WorkflowEvent>> LoadTailAsync(
            WorkflowStreamId streamId, StreamVersion afterVersion, CancellationToken cancellationToken)
        {
            if (ForcedTail is { } forced) return forced;
            var tail = await inner.LoadTailAsync(streamId, afterVersion, cancellationToken);
            if (CapturedTail is null && CapturedCheckpoint?.StreamVersion == afterVersion) CapturedTail = tail.ToArray();
            if (AdvanceAfterTail && tail.Count > 0 && Interlocked.Exchange(ref armed, 0) == 1)
            {
                Interleavings++;
                await advanceOtherHost(streamId.InstanceId);
            }
            return tail;
        }

        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
            string idempotencyKey,
            CancellationToken cancellationToken) =>
            ((IWorkflowStartIdempotencyStore)inner).GetStartedAsync(idempotencyKey, cancellationToken);
    }

}
