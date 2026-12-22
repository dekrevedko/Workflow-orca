using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Providers.Dag;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using OrcaCore.TestSupport;
using Xunit;

using DurableWorkflowEvent = global::OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Engine.Durable.Tests.Recovery;

public sealed class DurableRecoveryTests
{
    [Fact]
    [Trait("AC", "AC-301")]
    public async Task WaitingInstance_RehydrateAfterRestart_RemainsResumable()
    {
        var store = new InMemoryWorkflowProvider();
        var eventName = EventName.Create("recovery-resume");
        var correlation = CorrelationId.Create("waiting-restart");
        var definition = WaitingDefinition(DefinitionId.New(), eventName);
        var first = CreateFacade(store, store, store, driveAfterDelivery: true);
        var firstHandle = first.Registry.Register(definition).GetHandleOrThrow();
        var instanceId = (await firstHandle.StartOrGetAsync(
            new Input(correlation.Value),
            StartIdempotencyKey.Create("waiting-restart-start"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow().InstanceId;

        var replacement = CreateFacade(store, store, store, driveAfterDelivery: true);
        var replacementHandle = replacement.Registry.Register(definition).GetHandleOrThrow();
        var result = await replacement.Events.AcceptAsync(
            RecoveryEvent(instanceId, "waiting-restart-event", eventName, correlation),
            TestContext.Current.CancellationToken);
        var snapshot = await (await replacementHandle.GetInstanceAsync(
                instanceId,
                TestContext.Current.CancellationToken))
            .GetSnapshotAsync(TestContext.Current.CancellationToken);

        result.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-302")]
    public async Task FailedInlineConsumption_IsLaterAppliedWithoutBrokerResubmission(
        bool throwProviderFailure)
    {
        var store = new InMemoryWorkflowProvider();
        var eventStore = new FailOnceEventStore(store);
        var eventName = EventName.Create("crash-recovery");
        var correlation = CorrelationId.Create("crash-before-commit");
        var definition = WaitingDefinition(DefinitionId.New(), eventName);
        var first = CreateFacade(eventStore, store, store, driveAfterDelivery: false);
        var firstHandle = first.Registry.Register(definition).GetHandleOrThrow();
        var instanceId = (await firstHandle.StartOrGetAsync(
            new Input(correlation.Value),
            StartIdempotencyKey.Create("crash-before-commit-start"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow().InstanceId;
        var suffix = throwProviderFailure ? "provider-failure" : "conflict";
        var workflowEvent = RecoveryEvent(instanceId, $"crash-before-commit-{suffix}", eventName, correlation);
        eventStore.FailNextCommitBeforeApply(throwProviderFailure);

        var accepted = await first.Events.AcceptAsync(
            workflowEvent,
            TestContext.Current.CancellationToken);
        var afterFailure = await store.LoadTailAsync(
            new WorkflowStreamId(instanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);
        var replacement = CreateFacade(eventStore, store, store, driveAfterDelivery: false);
        _ = replacement.Registry.Register(definition).GetHandleOrThrow();
        var inboxPump = new DurableInboxContinuationPump(store, store, replacement.Runtime);
        var continuationPump = new DurableContinuationPump(
            store,
            replacement.Runtime,
            replacement.Processor,
            inboxStore: store);

        var matched = await inboxPump.PumpOnceAsync(10, TestContext.Current.CancellationToken);
        var continued = await continuationPump.PumpOnceAsync(
            new OutboxClaimRequest(10, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)),
            TestContext.Current.CancellationToken);
        var events = await store.LoadTailAsync(
            new WorkflowStreamId(instanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);
        var applied = await store.GetByEventIdAsync(
            workflowEvent.EventId,
            TestContext.Current.CancellationToken);

        afterFailure.OfType<WorkflowWaitMatchedEvent>().Should().BeEmpty();
        accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        matched.Should().Be(1);
        continued.Should().BePositive();
        applied.Value.State.Should().Be(InboxRecordState.Applied);
        events.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
        events.OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InboxPump_IsolatesRecordsAndRevisitsFailuresWithoutDrainingNewAcceptance(bool returnFailure)
    {
        var clock = new Clock(DateTimeOffset.Parse("2026-08-06T12:00:00Z"));
        var store = new InMemoryWorkflowProvider();
        var eventStore = new SelectivelyFailingEventStore(store, returnFailure);
        var eventName = EventName.Create("isolated-handoff");
        var definition = WaitingDefinition(DefinitionId.New(), eventName);
        var owner = CreateFacade(eventStore, store, store, driveAfterDelivery: false, clock.TimeProvider);
        var handle = owner.Registry.Register(definition).GetHandleOrThrow();
        var instances = new Dictionary<string, InstanceId>();
        foreach (var key in new[] { "a", "b", "c", "d", "e" })
        {
            instances[key] = (await handle.StartOrGetAsync(
                new Input($"isolated-{key}"),
                StartIdempotencyKey.Create($"isolated-start-{key}"),
                TestContext.Current.CancellationToken)).GetHandleOrThrow().InstanceId;
        }

        eventStore.FailCommitsFor(instances["a"], int.MaxValue);
        foreach (var key in new[] { "b", "c", "d", "e" })
        {
            eventStore.FailCommitsFor(instances[key], 1);
        }

        async Task<WorkflowInboundEvent> AcceptAsync(string key)
        {
            var inbound = RecoveryEvent(
                instances[key],
                $"isolated-event-{key}",
                eventName,
                CorrelationId.Create($"isolated-{key}"));
            var result = await owner.Events.AcceptAsync(inbound, TestContext.Current.CancellationToken);
            result.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
            return inbound;
        }

        var eventA = await AcceptAsync("a");
        var eventB = await AcceptAsync("b");
        var pump = new DurableInboxContinuationPump(
            store,
            store,
            owner.Runtime,
            clock.TimeProvider,
            maxFailuresBeforePoison: 3,
            initialFailureBackoff: TimeSpan.FromSeconds(1));

        (await pump.PumpOnceAsync(2, TestContext.Current.CancellationToken)).Should().Be(1);
        var afterFirstA = await store.GetByEventIdAsync(eventA.EventId, TestContext.Current.CancellationToken);
        var afterFirstB = await store.GetByEventIdAsync(eventB.EventId, TestContext.Current.CancellationToken);
        afterFirstA.Value.State.Should().Be(InboxRecordState.Received);
        afterFirstA.Value.HandoffFailureCount.Should().Be(1);
        afterFirstB.Value.State.Should().Be(InboxRecordState.Applied,
            "one failing record must not abort the rest of its batch");

        pump = new DurableInboxContinuationPump(
            store,
            store,
            owner.Runtime,
            clock.TimeProvider,
            maxFailuresBeforePoison: 3,
            initialFailureBackoff: TimeSpan.FromSeconds(1));

        var eventC = await AcceptAsync("c");
        clock.Advance(TimeSpan.FromSeconds(1));
        (await pump.PumpOnceAsync(2, TestContext.Current.CancellationToken)).Should().Be(1);
        (await store.GetByEventIdAsync(eventC.EventId, TestContext.Current.CancellationToken))
            .Value.State.Should().Be(InboxRecordState.Applied);

        var eventD = await AcceptAsync("d");
        clock.Advance(TimeSpan.FromSeconds(2));
        (await pump.PumpOnceAsync(2, TestContext.Current.CancellationToken)).Should().Be(1);
        (await store.GetByEventIdAsync(eventD.EventId, TestContext.Current.CancellationToken))
            .Value.State.Should().Be(InboxRecordState.Applied);

        var eventE = await AcceptAsync("e");
        (await pump.PumpOnceAsync(2, TestContext.Current.CancellationToken)).Should().Be(1);
        var poisonedA = await store.GetByEventIdAsync(eventA.EventId, TestContext.Current.CancellationToken);
        var appliedE = await store.GetByEventIdAsync(eventE.EventId, TestContext.Current.CancellationToken);

        poisonedA.Value.State.Should().Be(InboxRecordState.Poisoned);
        poisonedA.Value.HandoffFailureCount.Should().Be(3);
        poisonedA.Value.PoisonCode.Should().Be("inbox-continuation-failed");
        appliedE.Value.State.Should().Be(InboxRecordState.Applied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "DR-AC-003")]
    public async Task MatchedWaitIsDiscoveredWithinOnePollOrOneExpiryScan(bool loseOwner)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        using var store = new InMemoryWorkflowProvider(clock);
        var name = EventName.Create("bounded-wait");
        var contract = WorkflowEventContract.Create(name, EventContractVersion.Initial);
        var correlation = CorrelationId.Create("discovery");
        var definition = WaitingDefinition(DefinitionId.New(), name);
        var starter = CreateFacade(store, store, store, true, clock, contract);
        var handle = starter.Registry.Register(definition).GetHandleOrThrow();
        var instance = (await handle.StartOrGetAsync(new Input(correlation.Value),
            StartIdempotencyKey.Create("wait-discovery"), token)).GetHandleOrThrow();
        var id = instance.InstanceId;
        var callback = CreateFacade(store, store, store, false, clock, contract);
        var replacement = CreateFacade(store, store, store, false, clock, contract);
        replacement.Registry.Register(definition).GetHandleOrThrow();
        var request = PumpRequest() with
        {
            Capabilities = replacement.Runtime.Capabilities,
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue)
        };
        var pump = new DurableContinuationPump(store, replacement.Runtime, replacement.Processor, clock);
        // Settle earlier reminders so only the committed match can explain the discovery.
        while (await pump.PumpOnceAsync(request, token) > 0) { }
        var inbound = RecoveryEvent(id, "match", name, correlation);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await callback.Events.AcceptAsync(inbound, token));
        Assert.Single((await store.LoadTailAsync(new(id), StreamVersion.Empty, token)).OfType<WorkflowWaitMatchedEvent>());

        var start = clock.GetUtcNow();
        if (loseOwner)
        {
            // Simulate the dead host leaving both a live outbox claim and a grant behind.
            var held = Assert.Single(await store.ClaimAsync(request with { LeaseDuration = TimeSpan.FromMinutes(5) }, token));
            var authority = (IInstanceAuthorityStore)store.Events;
            var (lost, until) = await authority.UpdateAuthorityAsync(id.Value, (row, now) =>
                (row.Take(Guid.NewGuid(), "default", now, InstanceControl.None, driving: true), row.Until), token);
            Assert.NotNull(lost);
            var recovery = (IWorkerRecoverySelection)authority;
            var capabilities = replacement.Runtime.Capabilities!;
            Assert.DoesNotContain(id.Value, await recovery.DiscoverEligibleAsync(capabilities, 1, token, null));
            clock.Advance(until - start + TimeSpan.FromSeconds(5));
            Assert.True(clock.GetUtcNow() - start <= TimeSpan.FromSeconds(35));
            Assert.Contains(id.Value, await recovery.DiscoverEligibleAsync(capabilities, 1, token, null));
            Assert.Equal(OutboxRecordState.Claimed, (await store.GetStateAsync(held.OutboxRecordId, token)).Value);
            await replacement.Runtime.DriveAsync(id, DurableDriveMode.RequiredShared, token);
        }
        else
        {
            var reminder = Assert.Single(await store.ClaimAsync(request, token));
            Assert.Equal(start, clock.GetUtcNow());
            Assert.True(await store.ReleaseAsync(reminder.OutboxRecordId, reminder.DispatchAttempt, token));
            Assert.True(await pump.PumpOnceAsync(request, token) > 0);
        }
        Assert.Equal(WorkflowInstanceStatus.Completed, (await instance.GetSnapshotAsync(token)).Status);
        Assert.Single((await store.LoadTailAsync(new(id), StreamVersion.Empty, token)).OfType<WorkflowResumeConsumedEvent>());
    }

    [Fact]
    [Trait("AC", "DR-AC-009")]
    public async Task CallbackOnlyAcceptance_CommitsHandoffAndCompetingDefinitionOwnersResumeOnce()
    {
        var store = new InMemoryWorkflowProvider();
        var eventName = EventName.Create("callback-handoff");
        var correlation = CorrelationId.Create("callback-handoff");
        var definition = WaitingDefinition(DefinitionId.New(), eventName);
        var owner = CreateFacade(store, store, store, driveAfterDelivery: true);
        var instance = (await owner.Registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(
            new Input(correlation.Value),
            StartIdempotencyKey.Create("callback-handoff-start"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();
        var callback = CreateFacade(store, store, store, driveAfterDelivery: false);
        var inbound = RecoveryEvent(instance.InstanceId, "callback-handoff-event", eventName, correlation);

        var accepted = await callback.Events.AcceptAsync(inbound, TestContext.Current.CancellationToken);
        var beforePump = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var owned = await store.GetByEventIdAsync(inbound.EventId, TestContext.Current.CancellationToken);
        var beforePumpEvents = await store.LoadTailAsync(
            new WorkflowStreamId(instance.InstanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);

        var replacement = CreateFacade(store, store, store, driveAfterDelivery: false);
        _ = replacement.Registry.Register(definition).GetHandleOrThrow();
        var firstPump = new DurableContinuationPump(
            store,
            replacement.Runtime,
            replacement.Processor,
            inboxStore: store);
        var secondPump = new DurableContinuationPump(
            store,
            replacement.Runtime,
            replacement.Processor,
            inboxStore: store);
        var claimed = await Task.WhenAll(
            firstPump.PumpOnceAsync(PumpRequest(), TestContext.Current.CancellationToken),
            secondPump.PumpOnceAsync(PumpRequest(), TestContext.Current.CancellationToken));
        var afterPump = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var events = await store.LoadTailAsync(
            new WorkflowStreamId(instance.InstanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);

        accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        beforePump.Status.Should().Be(WorkflowInstanceStatus.Running,
            "the committed wait match is runnable before a definition owner claims its handoff");
        beforePumpEvents.OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty(
            "definition-less ingress must not run local workflow code");
        owned.Value.State.Should().Be(InboxRecordState.Applied,
            "the callback host commits the event and continuation handoff atomically");
        claimed.Sum().Should().BePositive();
        afterPump.Status.Should().Be(WorkflowInstanceStatus.Completed);
        events.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
        events.OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();
    }

    [Fact]
    public async Task DefinitionFanout_SnapshotsAllCurrentVersionsAndColdOwnerAppliesEachTargetOnce()
    {
        var store = new InMemoryWorkflowProvider();
        var definitionId = DefinitionId.New();
        var eventName = EventName.Create("definition-fanout-cold");
        var correlation = CorrelationId.Create("definition-fanout-cold");
        var stageEventName = EventName.Create("definition-fanout-stage");
        var versionOne = WaitingDefinition(definitionId, DefinitionVersion.Initial, eventName);
        var versionTwo = StagedFanoutDefinition(
            definitionId,
            new DefinitionVersion(2),
            stageEventName,
            eventName,
            correlation);
        var starter = CreateFacade(store, store, store, driveAfterDelivery: false);
        var versionOneHandle = starter.Registry.Register(versionOne).GetHandleOrThrow();
        var versionTwoHandle = starter.Registry.Register(versionTwo).GetHandleOrThrow();
        var first = (await versionOneHandle.StartOrGetAsync(
            new Input(correlation.Value),
            StartIdempotencyKey.Create("definition-fanout-v1"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();
        var second = (await versionTwoHandle.StartOrGetAsync(
            new Input("definition-fanout-release-v2"),
            StartIdempotencyKey.Create("definition-fanout-v2"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();

        var callbackOnly = CreateFacade(store, store, store, driveAfterDelivery: false);
        var inbound = RecoveryFanoutEvent(
            definitionId,
            "definition-fanout-event",
            eventName,
            correlation);
        var accepted = await callbackOnly.Events.AcceptAsync(inbound, TestContext.Current.CancellationToken);
        var beforeOwner = await store.ListDefinitionFanoutTargetsAsync(
            inbound.EventId,
            TestContext.Current.CancellationToken);

        var later = (await versionOneHandle.StartOrGetAsync(
            new Input("definition-fanout-later-correlation"),
            StartIdempotencyKey.Create("definition-fanout-later"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();
        var replacement = CreateFacade(store, store, store, driveAfterDelivery: false);
        _ = replacement.Registry.Register(versionOne).GetHandleOrThrow();
        _ = replacement.Registry.Register(versionTwo).GetHandleOrThrow();
        var inboxPump = new DurableInboxContinuationPump(store, store, replacement.Runtime);
        var continuationPump = new DurableContinuationPump(
            store,
            replacement.Runtime,
            replacement.Processor,
            inboxStore: store);

        var matched = await inboxPump.PumpOnceAsync(10, TestContext.Current.CancellationToken);
        var firstContinued = await continuationPump.PumpOnceAsync(
            PumpRequest(),
            TestContext.Current.CancellationToken);
        var staged = await replacement.Events.AcceptAsync(
            RecoveryEvent(
                second.InstanceId,
                "definition-fanout-release-event",
                stageEventName,
                CorrelationId.Create("definition-fanout-release-v2")),
            TestContext.Current.CancellationToken);
        var secondContinued = await continuationPump.PumpOnceAsync(
            PumpRequest(),
            TestContext.Current.CancellationToken);
        var finalContinued = await continuationPump.PumpOnceAsync(
            PumpRequest(),
            TestContext.Current.CancellationToken);
        var duplicate = await callbackOnly.Events.AcceptAsync(inbound, TestContext.Current.CancellationToken);
        var afterOwner = await store.ListDefinitionFanoutTargetsAsync(
            inbound.EventId,
            TestContext.Current.CancellationToken);
        var firstSnapshot = await first.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var secondSnapshot = await second.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var laterSnapshot = await later.GetSnapshotAsync(TestContext.Current.CancellationToken);

        accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        beforeOwner.Select(record => record.InstanceId).Should().BeEquivalentTo(
            [first.InstanceId, second.InstanceId]);
        beforeOwner.Count(record => record.State == InboxRecordState.Applied).Should().Be(1,
            "definition-less ingress may commit the matching wait but must leave execution to an owner");
        beforeOwner.Count(record => record.State == InboxRecordState.Received).Should().Be(1);
        matched.Should().Be(0);
        firstContinued.Should().BePositive();
        staged.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        secondContinued.Should().BePositive();
        finalContinued.Should().BePositive();
        duplicate.Should().BeOfType<WorkflowEventAcceptanceResult.Duplicate>();
        afterOwner.Should().OnlyContain(record => record.State == InboxRecordState.Applied);
        firstSnapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        secondSnapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        laterSnapshot.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        (await store.GetAsync(later.InstanceId, inbound.EventId, TestContext.Current.CancellationToken))
            .HasValue.Should().BeFalse("instances created after the committed snapshot are excluded");
    }

    [Fact]
    public async Task CallbackOnlyStartOrDeliver_PersistsDistinctInputThenColdOwnerMaterializesOnce()
    {
        var store = new InMemoryWorkflowProvider();
        var definitionId = DefinitionId.New();
        var eventName = EventName.Create("start-or-deliver-cold");
        var workflowInput = new Input("workflow-input-correlation");
        var eventPayload = new Input("event-payload-correlation");
        var startKey = StartIdempotencyKey.Create("start-or-deliver-cold-start");
        var definition = WaitingDefinition(definitionId, eventName);
        var callbackOnly = CreateFacade(store, store, store, driveAfterDelivery: false);
        var inbound = WorkflowInboundEvent<Input>.Create(
            WorkflowEventContract<Input>.Create(eventName, EventContractVersion.Initial),
            EventId.Create("start-or-deliver-cold-event"),
            CorrelationId.Create(workflowInput.Correlation),
            causationEventId: null,
            DateTimeOffset.Parse("2026-08-07T12:00:00Z"),
            new WorkflowEventRoute.StartOrDeliver<Input>(
                definitionId,
                DefinitionVersion.Initial,
                startKey,
                workflowInput),
            eventPayload);

        var accepted = await callbackOnly.Events.AcceptAsync(
            inbound,
            TestContext.Current.CancellationToken);
        var pending = await store.GetStartIntentAsync(startKey.Value, TestContext.Current.CancellationToken);
        var beforeOwner = await store.GetByEventIdAsync(inbound.EventId, TestContext.Current.CancellationToken);
        var startedBeforeOwner = await store.GetStartedAsync(startKey.Value, TestContext.Current.CancellationToken);
        var callbackOutbox = await store.ClaimAsync(10, TestContext.Current.CancellationToken);

        accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        pending.Value.State.Should().Be(InboxStartIntentState.Pending);
        beforeOwner.Value.State.Should().Be(InboxRecordState.Received);
        beforeOwner.Value.InstanceId.Should().BeNull();
        startedBeforeOwner.HasValue.Should().BeFalse();
        callbackOutbox.Should().BeEmpty(
            "definition-less callback acceptance must not execute workflow code or dispatch work");

        var conflictingInput = new Input("different-workflow-input");
        var conflictingInbound = WorkflowInboundEvent<Input>.Create(
            WorkflowEventContract<Input>.Create(eventName, EventContractVersion.Initial),
            EventId.Create("start-or-deliver-conflicting-event"),
            CorrelationId.Create(conflictingInput.Correlation),
            causationEventId: null,
            DateTimeOffset.Parse("2026-08-07T12:00:01Z"),
            new WorkflowEventRoute.StartOrDeliver<Input>(
                definitionId,
                DefinitionVersion.Initial,
                startKey,
                conflictingInput),
            eventPayload);
        var rejected = await callbackOnly.Events.AcceptAsync(
            conflictingInbound,
            TestContext.Current.CancellationToken);
        var startConflict = rejected.Should()
            .BeOfType<WorkflowEventAcceptanceResult.Rejected>().Subject.Reason.Should()
            .BeOfType<WorkflowEventAcceptanceRejection.StartConflict>().Subject.Conflict;
        startConflict.Key.Should().Be(startKey);
        startConflict.ExistingDefinitionId.Should().Be(definitionId);
        startConflict.ExistingDefinitionVersion.Should().Be(DefinitionVersion.Initial);
        startConflict.ExistingInputFingerprint.Should().NotBe(startConflict.AttemptedInputFingerprint);
        (await store.GetByEventIdAsync(
                conflictingInbound.EventId,
                TestContext.Current.CancellationToken))
            .HasValue.Should().BeFalse("known incompatible start bindings reject before event ownership");

        var owner = CreateFacade(store, store, store, driveAfterDelivery: false);
        var handle = owner.Registry.Register(definition).GetHandleOrThrow();
        var directStartConflict = await handle.StartOrGetAsync(
            conflictingInput,
            startKey,
            TestContext.Current.CancellationToken);
        var directConflict = directStartConflict.Should()
            .BeOfType<WorkflowStartResult<WorkflowInstanceHandle>.Conflict>()
            .Which.Error;
        directConflict.AttemptedInputFingerprint.Should().NotBe(
            directConflict.ExistingInputFingerprint,
            "a direct start must observe the incompatible pending reservation as a typed conflict");
        var inboxPump = new DurableInboxContinuationPump(store, store, owner.Runtime);
        var continuationPump = new DurableContinuationPump(
            store,
            owner.Runtime,
            owner.Processor,
            inboxStore: store);
        (await inboxPump.PumpOnceAsync(10, TestContext.Current.CancellationToken)).Should().BePositive();
        _ = await continuationPump.PumpOnceAsync(PumpRequest(), TestContext.Current.CancellationToken);
        _ = await continuationPump.PumpOnceAsync(PumpRequest(), TestContext.Current.CancellationToken);

        var materialized = await store.GetStartIntentAsync(startKey.Value, TestContext.Current.CancellationToken);
        var instance = await handle.GetInstanceAsync(
            materialized.Value.InstanceId!,
            TestContext.Current.CancellationToken);
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var events = await store.LoadTailAsync(
            new WorkflowStreamId(instance.InstanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);
        var ownedEvent = await store.GetByEventIdAsync(inbound.EventId, TestContext.Current.CancellationToken);

        materialized.Value.State.Should().Be(InboxStartIntentState.Materialized);
        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed,
            "the workflow input correlation, not the distinct event payload, must register the matching wait");
        ownedEvent.Value.State.Should().Be(InboxRecordState.Applied);
        events.OfType<WorkflowStartedEvent>().Should().ContainSingle();
        events.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
        events.OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();

        var duplicate = await callbackOnly.Events.AcceptAsync(inbound, TestContext.Current.CancellationToken);
        duplicate.Should().BeOfType<WorkflowEventAcceptanceResult.Duplicate>();
        (await store.LoadTailAsync(
                new WorkflowStreamId(instance.InstanceId),
                StreamVersion.Empty,
                TestContext.Current.CancellationToken))
            .OfType<WorkflowStartedEvent>().Should().ContainSingle();
    }

    [Theory]
    [Trait("AC", "AC-657")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue104_V1CannotPoisonOrClaimAcceptedV2Start(bool catalog)
    {
        using var store = new InMemoryWorkflowProvider();
        var token = TestContext.Current.CancellationToken;
        var id = DefinitionId.New();
        var name = EventName.Create("versioned-payment");
        var contract = WorkflowEventContract.Create(name, EventContractVersion.Initial);
        var key = StartIdempotencyKey.Create("unavailable-version");
        var prior = CreateFacade(store, store, store, true, reader: catalog ? contract : null);
        _ = prior.Registry.Register(WaitingDefinition(id, name)).GetHandleOrThrow();
        var inbound = WorkflowInboundEvent.Create(contract, EventId.Create("v2-start"),
            CorrelationId.Create("invoice"), null, DateTimeOffset.UnixEpoch,
            new WorkflowEventRoute.StartOrDeliver<Input>(id, new DefinitionVersion(2), key, new Input("invoice")));
        (await prior.Events.AcceptAsync(inbound, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        (await prior.Events.AcceptAsync(inbound, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Duplicate>();

        var oldPump = new DurableInboxContinuationPump(store.Inbox, store, prior.Runtime, maxFailuresBeforePoison: 1);
        for (var i = 0; i < 4; i++) (await oldPump.PumpOnceAsync(1, token)).Should().Be(0);
        var pending = (await store.GetStartIntentAsync(key.Value, token)).Value;
        pending.State.Should().Be(InboxStartIntentState.Pending);
        pending.PoisonCode.Should().BeNull();
        var accepted = (await store.GetByEventIdAsync(inbound.EventId, token)).Value;
        accepted.State.Should().Be(InboxRecordState.Received);
        accepted.HandoffFailureCount.Should().Be(0);
        accepted.HandoffRetryNotBefore.Should().BeNull();
        (await store.GetStartedAsync(key.Value, token)).HasValue.Should().BeFalse();

        var replacement = CreateFacade(store, store, store, true, reader: catalog ? contract : null);
        _ = replacement.Registry.Register(WaitingDefinition(id, new DefinitionVersion(2), name)).GetHandleOrThrow();
        var eligible = new DurableInboxContinuationPump(store.Inbox, store, replacement.Runtime);
        (await eligible.PumpOnceAsync(1, token)).Should().Be(1);
        var instance = (await store.GetStartIntentAsync(key.Value, token)).Value;
        instance.State.Should().Be(InboxStartIntentState.Materialized);
        var facts = await store.LoadTailAsync(new WorkflowStreamId(instance.InstanceId!), StreamVersion.Empty, token);
        facts.OfType<WorkflowStartedEvent>().Should().ContainSingle().Which.DefinitionVersion.Should().Be(new DefinitionVersion(2));
        facts.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
        (await store.GetByEventIdAsync(inbound.EventId, token)).Value.State.Should().Be(InboxRecordState.Applied);
    }

    [Theory]
    [Trait("AC", "AC-659")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignInboxPolls_DeferToBoundPartitionOrCallbackWithoutChargingAttempts(bool callback)
    {
        using var store = new InMemoryWorkflowProvider();
        var token = TestContext.Current.CancellationToken;
        var name = EventName.Create("partitioned");
        var contract = WorkflowEventContract.Create(name, EventContractVersion.Initial);
        var correlation = CorrelationId.Create("invoice");
        var definition = WaitingDefinition(DefinitionId.New(), name);
        var a = CreateFacade(store, store, store, false, reader: contract, partition: "A");
        var b = CreateFacade(store, store, store, false, reader: contract, partition: "B");
        var handle = a.Registry.Register(definition).GetHandleOrThrow();
        _ = b.Registry.Register(definition).GetHandleOrThrow();
        var id = (await handle.StartOrGetAsync(new Input(correlation.Value),
            StartIdempotencyKey.Create("bound-to-A"), token)).GetHandleOrThrow().InstanceId;
        var authority = (IInstanceAuthorityStore)store.Events;
        var epoch = await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Epoch, token);
        var item = RecoveryEvent(id, "foreign-observer", name, correlation);
        (await b.Events.AcceptAsync(item, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        var foreign = new DurableInboxContinuationPump(store.Inbox, store, b.Runtime, maxFailuresBeforePoison: 2);
        for (var i = 0; i < 8; i++) (await foreign.PumpOnceAsync(1, token)).Should().Be(0);
        var after = (await store.GetByEventIdAsync(item.EventId, token)).Value;
        after.State.Should().Be(InboxRecordState.Received);
        after.HandoffFailureCount.Should().Be(0);
        after.HandoffRetryNotBefore.Should().BeNull();
        (await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Epoch, token)).Should().Be(epoch);
        var eligible = callback
            ? CreateFacade(store, store, store, false, reader: contract, partition: null) : a;
        var pump = new DurableInboxContinuationPump(store.Inbox, store, eligible.Runtime);
        (await pump.PumpOnceAsync(1, token)).Should().Be(1);
        (await pump.PumpOnceAsync(1, token)).Should().Be(0);
        (await authority.UpdateAuthorityAsync(id.Value, (row, _) => row.Partition, token)).Should().Be("A");
        (await store.GetByEventIdAsync(item.EventId, token)).Value.State.Should().Be(InboxRecordState.Applied);
        (await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token))
            .OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
    }

    [Fact]
    [Trait("AC", "AC-659")]
    public async Task BusySibling_DoesNotExhaustInboxFailureBudget()
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new InMemoryWorkflowProvider();
        var name = EventName.Create("busy-sibling");
        var contract = WorkflowEventContract.Create(name, EventContractVersion.Initial);
        var correlation = CorrelationId.Create("invoice");
        var key = StartIdempotencyKey.Create("busy-sibling-start");
        var gate = new SiblingGate();
        using var services = new ServiceCollection().AddSingleton(gate).AddTransient<HoldSibling>().BuildServiceProvider();
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .Parallel<int>(branches => branches
                .Branch(AuthoredBranchId.Create("approval"), s => s.Value,
                    b => b.Wait(contract, _ => correlation).Return(s => s.Value))
                .Branch(AuthoredBranchId.Create("hold"), s => s.Value,
                    b => b.Then<HoldSibling>().Return(s => s.Value)))
            .WhenAll((s, _) => s.Value).End().Build();
        var worker = CreateFacade(store, store, store, true, reader: contract, services: services);
        var peer = CreateFacade(store, store, store, false, reader: contract, services: services);
        var handle = worker.Registry.Register(definition).GetHandleOrThrow();
        _ = peer.Registry.Register(definition).GetHandleOrThrow();
        var starter = Task.Run(async () =>
        {
            var instance = (await handle.StartOrGetAsync(42, key, token)).GetHandleOrThrow();
            for (var i = 0; i < 8 && !gate.Entered.Task.IsCompleted; i++)
                await worker.Runtime.DriveAsync(instance.InstanceId, token);
        }, token);
        var inbox = new DurableInboxContinuationPump(store.Inbox, store, peer.Runtime, maxFailuresBeforePoison: 2);
        WorkflowInboundEvent inbound;
        InstanceId id;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            id = (await store.GetStartedAsync(key.Value, token)).Value.InstanceId;
            (await store.GetAsync(id, token)).Value.ActiveWaits.Should().ContainSingle();
            inbound = RecoveryEvent(id, "busy-sibling-confirmation", name, correlation);
            (await peer.Events.AcceptAsync(inbound, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
            for (var turn = 0; turn < 8; turn++)
                (await inbox.PumpOnceAsync(1, token)).Should().Be(0);
            var current = (await store.GetByEventIdAsync(inbound.EventId, token)).Value;
            current.State.Should().Be(InboxRecordState.Received);
            current.HandoffFailureCount.Should().Be(0);
            current.HandoffRetryNotBefore.Should().BeNull();
            current.PoisonCode.Should().BeNull();
        }
        finally
        {
            gate.Release.TrySetResult();
            await starter.WaitAsync(TimeSpan.FromSeconds(10), token);
        }

        (await inbox.PumpOnceAsync(1, token)).Should().Be(1);
        (await inbox.PumpOnceAsync(1, token)).Should().Be(0);
        (await store.GetByEventIdAsync(inbound.EventId, token)).Value.State.Should().Be(InboxRecordState.Applied);
        (await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token))
            .OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
    }

    private sealed class SiblingGate
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class HoldSibling(SiblingGate gate) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(token);
            return new StepResult.Completed();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuationPump_DefersMissingVersionAndRejectsStructuralDrift(
        bool registerFingerprintDrift)
    {
        var store = new InMemoryWorkflowProvider();
        var definitionId = DefinitionId.New();
        var eventName = EventName.Create("exact-binding");
        var correlation = CorrelationId.Create("exact-binding");
        var definition = WaitingDefinition(definitionId, eventName);
        var owner = CreateFacade(store, store, store, driveAfterDelivery: true);
        var instance = (await owner.Registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(
            new Input(correlation.Value),
            StartIdempotencyKey.Create("exact-binding-start"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();
        var callback = CreateFacade(store, store, store, driveAfterDelivery: false);
        var inbound = RecoveryEvent(instance.InstanceId, "exact-binding-event", eventName, correlation);
        _ = await callback.Events.AcceptAsync(inbound, TestContext.Current.CancellationToken);

        var replacement = CreateFacade(store, store, store, driveAfterDelivery: false);
        if (registerFingerprintDrift)
        {
            var drifted = Workflow.Durable<RecoveryState>(definitionId, DefinitionVersion.Initial)
                .Init<Input>(input => new RecoveryState(input.Correlation))
                .Wait(
                    WorkflowEventContract.Create(eventName, EventContractVersion.Initial),
                    state => CorrelationId.Create(state.Value.Correlation))
                .End(WorkflowOutcomeName.Create("drifted"))
                .Build();
            drifted.DefinitionFingerprint.Should().NotBe(definition.DefinitionFingerprint);
            _ = replacement.Registry.Register(drifted).GetHandleOrThrow();
        }
        var pump = new DurableContinuationPump(
            store,
            replacement.Runtime,
            replacement.Processor,
            inboxStore: store);

        _ = await pump.PumpOnceAsync(PumpRequest(), TestContext.Current.CancellationToken);
        var poisoned = await store.GetByEventIdAsync(inbound.EventId, TestContext.Current.CancellationToken);
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var events = await store.LoadTailAsync(
            new WorkflowStreamId(instance.InstanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);

        if (!registerFingerprintDrift)
        {
            events.OfType<WorkflowParkedEvent>().Should().BeEmpty();
            poisoned.Value.State.Should().Be(InboxRecordState.Applied);
            _ = replacement.Registry.Register(definition).GetHandleOrThrow();
            _ = await pump.PumpOnceAsync(PumpRequest(), TestContext.Current.CancellationToken);
            (await instance.GetSnapshotAsync(TestContext.Current.CancellationToken)).Status.Should().Be(WorkflowInstanceStatus.Completed);
            return;
        }

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Waiting,
            "parked version binding remains a nonterminal operational wait on the application surface");
        poisoned.Value.State.Should().Be(InboxRecordState.Applied);
        poisoned.Value.PoisonCode.Should().BeNull();
        events.OfType<WorkflowResumeConsumedEvent>().Should().BeEmpty();
    }

    [Fact]
    public async Task VersionBindingParkReadFailure_RetriesContinuationWithoutReopeningAppliedInbox()
    {
        var clock = new Clock(DateTimeOffset.Parse("2026-08-06T13:00:00Z"));
        var store = new InMemoryWorkflowProvider();
        var eventStore = new FailOnceEventStore(store);
        var eventName = EventName.Create("binding-poison-retry");
        var correlation = CorrelationId.Create("binding-poison-retry");
        var definition = WaitingDefinition(DefinitionId.New(), eventName);
        var owner = CreateFacade(eventStore, store, store, driveAfterDelivery: true, clock.TimeProvider);
        var instance = (await owner.Registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(
            new Input(correlation.Value),
            StartIdempotencyKey.Create("binding-poison-retry-start"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();
        var callback = CreateFacade(eventStore, store, store, driveAfterDelivery: false, clock.TimeProvider);
        var inbound = RecoveryEvent(
            instance.InstanceId,
            "binding-poison-retry-event",
            eventName,
            correlation);
        _ = await callback.Events.AcceptAsync(inbound, TestContext.Current.CancellationToken);
        var claimed = await store.ClaimAsync(
            new OutboxClaimRequest(10, clock.Now, TimeSpan.FromMinutes(1)) { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) },
            TestContext.Current.CancellationToken);
        claimed.Should().NotBeEmpty();
        foreach (var record in claimed)
        {
            await store.ReleaseAsync(record.OutboxRecordId, record.DispatchAttempt, TestContext.Current.CancellationToken);
        }

        var replacement = CreateFacade(eventStore, store, eventStore, driveAfterDelivery: false, clock.TimeProvider);
        // Exercise genuine same-version structural drift, not a missing host registration.
        var drifted = Workflow.Durable<RecoveryState>(definition.DefinitionId, DefinitionVersion.Initial)
            .Init<Input>(input => new RecoveryState(input.Correlation))
            .Wait(
                WorkflowEventContract.Create(eventName, EventContractVersion.Initial),
                state => CorrelationId.Create(state.Value.Correlation))
            .End(WorkflowOutcomeName.Create("drifted"))
            .Build();
        _ = replacement.Registry.Register(drifted).GetHandleOrThrow();
        var pump = new DurableContinuationPump(
            store,
            replacement.Runtime,
            replacement.Processor,
            clock.TimeProvider,
            inboxStore: eventStore);
        eventStore.FailReadAfterPark();

        _ = await pump.PumpOnceAsync(
            new OutboxClaimRequest(10, clock.Now, TimeSpan.FromMinutes(1)),
            TestContext.Current.CancellationToken);
        foreach (var record in claimed)
        {
            (await store.GetStateAsync(record.OutboxRecordId, TestContext.Current.CancellationToken))
                .Value.Should().Be(OutboxRecordState.Retryable);
        }
        (await store.GetByEventIdAsync(inbound.EventId, TestContext.Current.CancellationToken))
            .Value.State.Should().Be(InboxRecordState.Applied);

        clock.Advance(TimeSpan.FromSeconds(1));
        // This test port does not advertise grouping. PR-084 admits one head per
        // instance per turn and releases siblings for subsequent discovery.
        for (var turn = 1; turn <= claimed.Count; turn++)
        {
            _ = await pump.PumpOnceAsync(
                new OutboxClaimRequest(10, clock.Now, TimeSpan.FromMinutes(1)),
                TestContext.Current.CancellationToken);
            var states = await Task.WhenAll(claimed.Select(record =>
                store.GetStateAsync(record.OutboxRecordId, TestContext.Current.CancellationToken)));
            states.Count(state => state.Value == OutboxRecordState.Poisoned).Should().Be(turn);
            states.Count(state => state.Value == OutboxRecordState.Retryable).Should().Be(claimed.Count - turn);
            (await store.GetByEventIdAsync(inbound.EventId, TestContext.Current.CancellationToken))
                .Value.State.Should().Be(InboxRecordState.Applied);
        }
    }

    [Fact]
    [Trait("AC", "AC-316")]
    public async Task HostKilledBeforeShutdownHook_LosesNoCommittedTransition()
    {
        var store = new InMemoryWorkflowProvider();
        var eventName = EventName.Create("committed-transition");
        var correlation = CorrelationId.Create("host-killed");
        var definition = WaitingDefinition(DefinitionId.New(), eventName);
        var idempotencyKey = StartIdempotencyKey.Create("host-killed-start");
        var first = CreateFacade(store, store, store, driveAfterDelivery: false);
        var firstHandle = first.Registry.Register(definition).GetHandleOrThrow();
        var instanceId = (await firstHandle.StartOrGetAsync(
            new Input(correlation.Value),
            idempotencyKey,
            TestContext.Current.CancellationToken)).GetHandleOrThrow().InstanceId;
        var accepted = await first.Events.AcceptAsync(
            RecoveryEvent(instanceId, "host-killed-event", eventName, correlation),
            TestContext.Current.CancellationToken);

        var replacement = CreateFacade(store, store, store, driveAfterDelivery: true);
        var replacementHandle = replacement.Registry.Register(definition).GetHandleOrThrow();
        var restarted = await replacementHandle.StartOrGetAsync(
            new Input(correlation.Value),
            idempotencyKey,
            TestContext.Current.CancellationToken);
        var snapshot = await restarted.GetHandleOrThrow()
            .GetSnapshotAsync(TestContext.Current.CancellationToken);
        var events = await store.LoadTailAsync(
            new WorkflowStreamId(instanceId),
            StreamVersion.Empty,
            TestContext.Current.CancellationToken);

        accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        restarted.Should()
            .BeOfType<WorkflowStartResult<WorkflowInstanceHandle>.Accepted>()
            .Which.WasExisting.Should().BeTrue();
        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        events.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
        events.OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle();
    }

    [Fact]
    public async Task CheckpointPlusTail_RehydratesWithoutGenesisReplay()
    {
        var store = new InMemoryWorkflowProvider();
        var eventName = EventName.Create("checkpoint-tail");
        var correlation = CorrelationId.Create("checkpoint-tail");
        var definition = WaitingDefinition(DefinitionId.New(), eventName);
        var idempotencyKey = StartIdempotencyKey.Create("checkpoint-tail-start");
        var first = CreateFacade(store, store, store, driveAfterDelivery: false);
        var firstHandle = first.Registry.Register(definition).GetHandleOrThrow();
        var instanceId = (await firstHandle.StartOrGetAsync(
            new Input(correlation.Value),
            idempotencyKey,
            TestContext.Current.CancellationToken)).GetHandleOrThrow().InstanceId;
        var checkpoint = await store.LoadCheckpointAsync(instanceId, TestContext.Current.CancellationToken);

        await first.Events.AcceptAsync(
            RecoveryEvent(instanceId, "checkpoint-tail-event", eventName, correlation),
            TestContext.Current.CancellationToken);
        var replacement = CreateFacade(store, store, store, driveAfterDelivery: true);
        var replacementHandle = replacement.Registry.Register(definition).GetHandleOrThrow();
        var restarted = await replacementHandle.StartOrGetAsync(
            new Input(correlation.Value),
            idempotencyKey,
            TestContext.Current.CancellationToken);
        var snapshot = await restarted.GetHandleOrThrow()
            .GetSnapshotAsync(TestContext.Current.CancellationToken);
        var tail = await store.LoadTailAsync(
            new WorkflowStreamId(instanceId),
            checkpoint.Value.StreamVersion,
            TestContext.Current.CancellationToken);

        checkpoint.HasValue.Should().BeTrue();
        checkpoint.Value.StreamVersion.Value.Should().BeGreaterThan(0);
        tail.OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle();
        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
    }

    private static DurableWorkflowDefinition<Input> WaitingDefinition(
        DefinitionId definitionId,
        EventName eventName)
        => WaitingDefinition(definitionId, DefinitionVersion.Initial, eventName);

    private static DurableWorkflowDefinition<Input> WaitingDefinition(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        EventName eventName)
    {
        return Workflow.Durable<RecoveryState>(definitionId, definitionVersion)
            .Init<Input>(input => new RecoveryState(input.Correlation))
            .Wait(WorkflowEventContract.Create(eventName, EventContractVersion.Initial), state => CorrelationId.Create(state.Value.Correlation))
            .End(WorkflowOutcomeName.Create("recovered"))
            .Build();
    }

    private static DurableWorkflowDefinition<Input> StagedFanoutDefinition(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        EventName stageEventName,
        EventName fanoutEventName,
        CorrelationId fanoutCorrelation)
    {
        return Workflow.Durable<RecoveryState>(definitionId, definitionVersion)
            .Init<Input>(input => new RecoveryState(input.Correlation))
            .Wait(
                WorkflowEventContract.Create(stageEventName, EventContractVersion.Initial),
                state => CorrelationId.Create(state.Value.Correlation))
            .Wait(
                WorkflowEventContract.Create(fanoutEventName, EventContractVersion.Initial),
                _ => fanoutCorrelation)
            .End(WorkflowOutcomeName.Create("recovered"))
            .Build();
    }

    private static WorkflowInboundEvent RecoveryFanoutEvent(
        DefinitionId definitionId,
        string eventId,
        EventName eventName,
        CorrelationId correlation)
    {
        return WorkflowInboundEvent.Create(
            WorkflowEventContract.Create(eventName, EventContractVersion.Initial),
            EventId.Create(eventId),
            correlation,
            causationEventId: null,
            DateTimeOffset.Parse("2026-07-30T12:00:00Z"),
            new WorkflowEventRoute.DefinitionFanout(definitionId));
    }

    private static WorkflowInboundEvent RecoveryEvent(
        InstanceId instanceId,
        string eventId,
        EventName eventName,
        CorrelationId correlation)
    {
        return WorkflowInboundEvent.Create(
            WorkflowEventContract.Create(eventName, EventContractVersion.Initial),
            EventId.Create(eventId),
            correlation,
            causationEventId: null,
            DateTimeOffset.Parse("2026-07-30T12:00:00Z"),
            new WorkflowEventRoute.Direct(instanceId));
    }

    private static OutboxClaimRequest PumpRequest() =>
        new(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

    private static FacadeServices CreateFacade(
        IWorkflowEventStore eventStore,
        IWorkflowProjectionStore projectionStore,
        IWorkflowInboxStore inboxStore,
        bool driveAfterDelivery,
        TimeProvider? timeProvider = null,
        WorkflowEventContract? reader = null,
        IServiceProvider? services = null,
        string? partition = "default")
    {
        timeProvider ??= TimeProvider.System;
        var notifications = new DurableFacadeNotificationHub();
        var registry = new DurableDefinitionRegistry();
        if (reader is not null)
        {
            var store = (InMemoryWorkflowProvider)eventStore;
            eventStore = store.Events;
            inboxStore = store.Inbox;
            var bindings = new DurableContractBindings(store.ContractCatalog,
                [new EventAdapterMapping(reader, false, null)]);
            bindings.InstallReaders();
            registry = services is null
                ? new DurableDefinitionRegistry { Contracts = bindings, Partition = partition }
                : new DurableDefinitionRegistry(services) { Contracts = bindings, Partition = partition };
        }
        var commandRuntime = new DurableCommandRuntime(eventStore) { Partition = partition };
        var processor = new DurableCommandProcessor(commandRuntime, notifications)
            { Definitions = reader is null ? null : registry };
        var runtime = new DurableWorkflowRuntime(
            processor,
            registry,
            timeProvider,
            projectionStore: projectionStore);
        return new FacadeServices(
            new DurableWorkflowDefinitionRegistry(
                runtime,
                projectionStore,
                eventStore,
                processor,
                notifications,
                timeProvider),
            new DurableWorkflowEventIngressCore(
                runtime,
                projectionStore,
                inboxStore,
                driveAfterDelivery),
            runtime,
            processor);
    }

    private sealed record FacadeServices(
        DurableWorkflowDefinitionRegistry Registry,
        DurableWorkflowEventIngressCore Events,
        DurableWorkflowRuntime Runtime,
        DurableCommandProcessor Processor);

    private sealed class FailOnceEventStore(InMemoryWorkflowProvider inner) :
        IWorkflowEventStore,
        IWorkflowInboxStore,
        IWorkflowStartIdempotencyStore
    {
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

        private int failNextCommit;
        private int failParkRead;

        internal void FailNextCommitBeforeApply(bool throwProviderFailure)
        {
            Interlocked.Exchange(ref failNextCommit, throwProviderFailure ? 2 : 1);
        }

        internal void FailReadAfterPark()
        {
            Interlocked.Exchange(ref failParkRead, 1);
        }

        public Task<Option<CheckpointWrite>> LoadCheckpointAsync(
            InstanceId instanceId,
            CancellationToken cancellationToken) =>
            inner.LoadCheckpointAsync(instanceId, cancellationToken);

        public Task<Result<AppendEventsResult>> AppendAsync(
            ProviderCommitBatch batch,
            CancellationToken cancellationToken)
        {
            return Interlocked.Exchange(ref failNextCommit, 0) switch
            {
                1 => Task.FromResult(EventStoreConflict.ExpectedVersionMismatch(
                    batch.ExpectedVersion,
                    batch.ExpectedVersion)),
                2 => Task.FromException<Result<AppendEventsResult>>(
                    new InvalidOperationException("Injected provider failure after inbox ownership.")),
                _ => inner.AppendAsync(batch, cancellationToken)
            };
        }

        public Task<IReadOnlyList<DurableWorkflowEvent>> LoadTailAsync(
            WorkflowStreamId streamId,
            StreamVersion afterVersion,
            CancellationToken cancellationToken) =>
            ReadTailAsync(streamId, afterVersion, cancellationToken);

        private async Task<IReadOnlyList<DurableWorkflowEvent>> ReadTailAsync(
            WorkflowStreamId streamId, StreamVersion afterVersion, CancellationToken cancellationToken)
        {
            var tail = await inner.LoadTailAsync(streamId, afterVersion, cancellationToken);
            if (tail.OfType<WorkflowParkedEvent>().Any() && Interlocked.Exchange(ref failParkRead, 0) == 1)
                throw new InvalidOperationException("Injected failure while observing a committed park.");
            return tail;
        }

        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
            string idempotencyKey,
            CancellationToken cancellationToken) =>
            inner.GetStartedAsync(idempotencyKey, cancellationToken);

        public Task<Option<InboxRecord>> GetAsync(
            InstanceId instanceId,
            EventId eventId,
            CancellationToken cancellationToken) =>
            inner.GetAsync(instanceId, eventId, cancellationToken);

        public Task<Option<InboxRecord>> GetByEventIdAsync(
            EventId eventId,
            CancellationToken cancellationToken) =>
            inner.GetByEventIdAsync(eventId, cancellationToken);

        public Task<InboxAcceptanceCommitResult> AcceptAsync(
            InboxAcceptance acceptance,
            CancellationToken cancellationToken) =>
            inner.AcceptAsync(acceptance, cancellationToken);

        public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(
            InboxMatchRequest request,
            CancellationToken cancellationToken) =>
            inner.GetMatchSnapshotAsync(request, cancellationToken);

        public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(
            long afterAcceptanceSequence,
            int maxCount,
            CancellationToken cancellationToken) =>
            inner.ListReceivedAsync(afterAcceptanceSequence, maxCount, cancellationToken);

        public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(
            DateTimeOffset eligibleAt,
            int maxCount,
            CancellationToken cancellationToken) =>
            inner.ListHandoffRetriesAsync(eligibleAt, maxCount, cancellationToken);

        public Task MarkPoisonedAsync(
            EventId eventId,
            InboxRecordState expectedState,
            string code,
            string? detail,
            CancellationToken cancellationToken)
        {
            return inner.MarkPoisonedAsync(eventId, expectedState, code, detail, cancellationToken);
        }

        public Task RecordHandoffFailureAsync(
            EventId eventId,
            InboxRecordState expectedState,
            int expectedFailureCount,
            int maxFailureCount,
            DateTimeOffset retryNotBefore,
            string code,
            string? detail,
            CancellationToken cancellationToken) =>
            inner.RecordHandoffFailureAsync(
                eventId,
                expectedState,
                expectedFailureCount,
                maxFailureCount,
                retryNotBefore,
                code,
                detail,
                cancellationToken);
    }

    private sealed class SelectivelyFailingEventStore(InMemoryWorkflowProvider inner, bool returnFailure) :
        IWorkflowEventStore,
        IWorkflowInboxStore
    {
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

        private readonly object gate = new();
        private readonly Dictionary<InstanceId, int> remainingFailures = [];

        internal void FailCommitsFor(InstanceId instanceId, int count)
        {
            lock (gate)
            {
                remainingFailures[instanceId] = count;
            }
        }

        public Task<Option<CheckpointWrite>> LoadCheckpointAsync(
            InstanceId instanceId,
            CancellationToken cancellationToken) =>
            inner.LoadCheckpointAsync(instanceId, cancellationToken);

        public Task<Result<AppendEventsResult>> AppendAsync(
            ProviderCommitBatch batch,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (remainingFailures.TryGetValue(batch.StreamId.InstanceId, out var remaining) && remaining > 0)
                {
                    if (remaining != int.MaxValue)
                    {
                        remainingFailures[batch.StreamId.InstanceId] = remaining - 1;
                    }

                    if (returnFailure)
                        return Task.FromResult(Result<AppendEventsResult>.Failure(
                            new global::OrcaCore.Abstractions.Errors.WorkflowLifecycleException("Provider write failed.")));
                    return Task.FromException<Result<AppendEventsResult>>(
                        new InvalidOperationException("Injected persistent provider failure."));
                }
            }

            return inner.AppendAsync(batch, cancellationToken);
        }

        public Task<IReadOnlyList<DurableWorkflowEvent>> LoadTailAsync(
            WorkflowStreamId streamId,
            StreamVersion afterVersion,
            CancellationToken cancellationToken) =>
            inner.LoadTailAsync(streamId, afterVersion, cancellationToken);

        public Task<InboxAcceptanceCommitResult> AcceptAsync(
            InboxAcceptance acceptance,
            CancellationToken cancellationToken) =>
            inner.AcceptAsync(acceptance, cancellationToken);

        public Task<Option<InboxRecord>> GetAsync(
            InstanceId instanceId,
            EventId eventId,
            CancellationToken cancellationToken) =>
            inner.GetAsync(instanceId, eventId, cancellationToken);

        public Task<Option<InboxRecord>> GetByEventIdAsync(
            EventId eventId,
            CancellationToken cancellationToken) =>
            inner.GetByEventIdAsync(eventId, cancellationToken);

        public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(
            InboxMatchRequest request,
            CancellationToken cancellationToken) =>
            inner.GetMatchSnapshotAsync(request, cancellationToken);

        public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(
            long afterAcceptanceSequence,
            int maxCount,
            CancellationToken cancellationToken) =>
            inner.ListReceivedAsync(afterAcceptanceSequence, maxCount, cancellationToken);

        public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(
            DateTimeOffset eligibleAt,
            int maxCount,
            CancellationToken cancellationToken) =>
            inner.ListHandoffRetriesAsync(eligibleAt, maxCount, cancellationToken);

        public Task MarkPoisonedAsync(
            EventId eventId,
            InboxRecordState expectedState,
            string code,
            string? detail,
            CancellationToken cancellationToken) =>
            inner.MarkPoisonedAsync(eventId, expectedState, code, detail, cancellationToken);

        public Task RecordHandoffFailureAsync(
            EventId eventId,
            InboxRecordState expectedState,
            int expectedFailureCount,
            int maxFailureCount,
            DateTimeOffset retryNotBefore,
            string code,
            string? detail,
            CancellationToken cancellationToken) =>
            inner.RecordHandoffFailureAsync(
                eventId,
                expectedState,
                expectedFailureCount,
                maxFailureCount,
                retryNotBefore,
                code,
                detail,
                cancellationToken);
    }

    private sealed record Input(string Correlation);

    private sealed record RecoveryState(string Correlation);
}
