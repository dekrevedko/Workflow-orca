using AwesomeAssertions;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Providers.InMemory;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Outbox;

public sealed class DurableOutboxTests
{
    [Theory]
    [InlineData("dag-child-start-v1")]
    [InlineData("dag-child-join-v1")]
    [InlineData("dag-child-cancel-v1")]
    [InlineData("dag-run-ready-v1")]
    [InlineData("workflow-event")]
    [InlineData("application")]
    public async Task ContinuationPump_ReleasesEveryForeignKindBeforePayloadMaterialization(string kind)
    {
        using var provider = new OrcaCore.Engine.Durable.Tests.Support.DurableTestStore();
        var processor = new OrcaCore.Engine.Durable.Execution.DurableCommandProcessor(provider);
        var runtime = new OrcaCore.Engine.Durable.Execution.DurableWorkflowRuntime(processor,
            new OrcaCore.Engine.Durable.Definitions.DurableDefinitionRegistry(), TimeProvider.System);
        var write = new OutboxWrite(OutboxRecordId.New(), kind, "malformed"u8.ToArray()) { DispatchAttempt = 1 };
        var outbox = new SelectorIgnoringOutboxStore(write);
        var pump = new OrcaCore.Engine.Durable.Driver.DurableContinuationPump(outbox, runtime, processor);
        // DR-085 rejects a selector violation as a provider fault. A known live
        // attempt must still be released, even when its payload cannot be read.
        await Assert.ThrowsAsync<InvalidDataException>(() => pump.PumpOnceAsync(
            new(1, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5)), TestContext.Current.CancellationToken));
        outbox.Released.Should().ContainSingle().Which.Should().Be(write.OutboxRecordId);
        outbox.MarkedStates.Should().BeEmpty();
    }

    [Theory]
    [InlineData("dag-child-start-v1")]
    [InlineData("dag-child-join-v1")]
    [InlineData("dag-child-cancel-v1")]
    [InlineData("dag-run-ready-v1")]
    public async Task ExternalOutboxPump_RejectsDagKindsEvenIfTheProviderOrCallerSelectsThem(string kind)
    {
        foreach (var explicitSelector in new[] { false, true })
        {
            var record = new OutboxWrite(OutboxRecordId.New(), kind, [1]);
            var store = new SelectorIgnoringOutboxStore(record);
            var dispatcher = new FakeMessageDispatcher();
            var request = new OutboxClaimRequest(1,DateTimeOffset.UtcNow,TimeSpan.FromSeconds(5))
            {
                KindSelector = explicitSelector ? OutboxKindSelector.Including(kind) : null
            };
            (await new DurableOutboxPump(store,dispatcher).PumpOnceAsync(request,TestContext.Current.CancellationToken)).Should().Be(0);
            store.Released.Should().ContainSingle().Which.Should().Be(record.OutboxRecordId);
            dispatcher.Dispatched.Should().BeEmpty();
            store.CapturedRequest!.KindSelector!.Matches(kind).Should().BeFalse("a caller cannot widen the runtime partition even at claim time");
        }
    }

    [Fact]
    [Trait("AC", "AC-310")]
    public async Task CommitFailure_DoesNotExposeOutboxRecordToDispatcher()
    {
        var store = new FakeWorkflowEventStore();
        store.FailNextCommitBeforeApply();

        await store.AppendAsync(
            Batch(OutboxRecordId.New()),
            TestContext.Current.CancellationToken);
        var claimed = await store.ClaimAsync(10, TestContext.Current.CancellationToken);

        claimed.Should().BeEmpty();
    }

    [Fact]
    [Trait("AC", "AC-651")]
    public async Task OutboxPump_ReportsFailedMarkAfterSettlingOtherClaims()
    {
        var first = new OutboxWrite(OutboxRecordId.New(), "application", [1]) { DispatchAttempt = 2 };
        var second = new OutboxWrite(OutboxRecordId.New(), "application", [2]) { DispatchAttempt = 1 };
        var store = new SelectorIgnoringOutboxStore(first, second) { FailMark = first.OutboxRecordId };
        var dispatcher = new FakeMessageDispatcher();
        var pump = new DurableOutboxPump(store, dispatcher);

        await Assert.ThrowsAsync<IOException>(() => pump.PumpOnceAsync(2, TestContext.Current.CancellationToken));
        Assert.Equal([first.OutboxRecordId], store.Released);
        Assert.Equal([OutboxRecordState.Dispatched], store.MarkedStates);
        Assert.Equal(2, dispatcher.Dispatched.Count);
    }

    [Fact]
    [Trait("AC", "AC-651")]
    public async Task OutboxPump_DispatcherCancellationDoesNotAbandonUnrelatedClaims()
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryWorkflowProvider();
        var first = OutboxRecordId.New();
        var second = OutboxRecordId.New();
        Assert.True((await store.AppendAsync(Batch(first), token)).IsSuccess);
        Assert.True((await store.AppendAsync(Batch(second), token)).IsSuccess);
        var dispatcher = new CancellingDispatcher();

        Assert.Equal(1, await new DurableOutboxPump(store, dispatcher).PumpOnceAsync(2, token));

        var retried = Assert.Single(await store.ClaimAsync(2, token));
        Assert.Equal(dispatcher.Cancelled, retried.OutboxRecordId);
        Assert.Equal(2, retried.DispatchAttempt);
        var healthy = first == retried.OutboxRecordId ? second : first;
        Assert.Equal(OutboxRecordState.Dispatched, (await store.GetStateAsync(healthy, token)).Value);
    }

    private sealed class CancellingDispatcher : IMessageDispatcher
    {
        internal OutboxRecordId? Cancelled { get; private set; }
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token)
        {
            if (Cancelled is not null) return Task.FromResult(DispatchResult.Success);
            Cancelled = record.OutboxRecordId;
            return Task.FromCanceled<DispatchResult>(new CancellationToken(canceled: true));
        }
    }

    [Fact]
    public async Task OutboxPump_ClaimsDispatchesAndMarksSuccess()
    {
        var recordId = OutboxRecordId.New();
        var store = new InMemoryWorkflowProvider();
        await store.AppendAsync(Batch(recordId), TestContext.Current.CancellationToken);
        var dispatcher = new FakeMessageDispatcher();
        var pump = new DurableOutboxPump(store, dispatcher);

        var count = await pump.PumpOnceAsync(10, TestContext.Current.CancellationToken);
        var state = await store.GetStateAsync(recordId, TestContext.Current.CancellationToken);

        count.Should().Be(1);
        dispatcher.Dispatched.Should().ContainSingle(record => record.OutboxRecordId == recordId);
        state.Value.Should().Be(OutboxRecordState.Dispatched);
    }

    [Fact]
    [Trait("AC", "DR-AC-029")]
    public async Task ExternalOutboxPump_NeverDispatchesInternalContinuationRecords()
    {
        var continueId = OutboxRecordId.New();
        var externalId = OutboxRecordId.New();
        var store = new InMemoryWorkflowProvider();
        var batch = Batch(externalId, "status") with
        {
            OutboxRecords =
            [
                new OutboxWrite(continueId, OutboxKinds.Continue, [1]),
                new OutboxWrite(externalId, "status", [2])
            ]
        };
        await store.AppendAsync(batch, TestContext.Current.CancellationToken);
        var dispatcher = new FakeMessageDispatcher();

        var count = await new DurableOutboxPump(store, dispatcher)
            .PumpOnceAsync(10, TestContext.Current.CancellationToken);
        var continuationClaims = await store.ClaimAsync(
            new OutboxClaimRequest(10, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
            {
                KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue)
            },
            TestContext.Current.CancellationToken);

        count.Should().Be(1);
        dispatcher.Dispatched.Should().ContainSingle().Which.OutboxRecordId.Should().Be(externalId);
        dispatcher.Dispatched.Should().NotContain(record => record.Kind == OutboxKinds.Continue);
        continuationClaims.Should().ContainSingle().Which.OutboxRecordId.Should().Be(continueId);
    }

    [Fact]
    public async Task OutboxPump_ReleasesProviderRecordsOutsideTheSelectedLane()
    {
        var workflowEvent = new OutboxWrite(
            OutboxRecordId.New(),
            OutboxKinds.WorkflowEvent,
            [1]);
        var legacyStore = new SelectorIgnoringOutboxStore(workflowEvent);
        var legacyDispatcher = new FakeMessageDispatcher();

        await new DurableOutboxPump(legacyStore, legacyDispatcher)
            .PumpOnceAsync(1, TestContext.Current.CancellationToken);

        legacyStore.CapturedRequest!.KindSelector!.Exclude.Should()
            .BeEquivalentTo(OutboxKinds.Continue, OutboxKinds.WorkflowEvent,
                "dag-child-start-v1", "dag-child-join-v1", "dag-child-cancel-v1", "dag-run-ready-v1");
        legacyStore.Released.Should().ContainSingle().Which.Should().Be(workflowEvent.OutboxRecordId);
        legacyDispatcher.Dispatched.Should().BeEmpty();

        var unrelated = new OutboxWrite(OutboxRecordId.New(), "status", [2]);
        var workflowEventStore = new SelectorIgnoringOutboxStore(unrelated);
        var workflowEventDispatcher = new FakeMessageDispatcher();
        var request = new OutboxClaimRequest(1, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.WorkflowEvent)
        };

        await new DurableOutboxPump(workflowEventStore, workflowEventDispatcher)
            .PumpOnceAsync(request, TestContext.Current.CancellationToken);

        workflowEventStore.Released.Should().ContainSingle().Which.Should().Be(unrelated.OutboxRecordId);
        workflowEventDispatcher.Dispatched.Should().BeEmpty();

        var continuation = new OutboxWrite(
            OutboxRecordId.New(),
            OutboxKinds.Continue,
            [3]);
        var continuationStore = new SelectorIgnoringOutboxStore(continuation);
        var continuationDispatcher = new FakeMessageDispatcher();
        var continuationRequest = new OutboxClaimRequest(1, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue)
        };

        await new DurableOutboxPump(continuationStore, continuationDispatcher)
            .PumpOnceAsync(continuationRequest, TestContext.Current.CancellationToken);

        continuationStore.Released.Should().ContainSingle().Which.Should().Be(continuation.OutboxRecordId);
        continuationDispatcher.Dispatched.Should().BeEmpty();
    }

    [Fact]
    public async Task OutboxPump_LegacyStorePreservesPermanentTerminalityAndOneObservation()
    {
        var record = new OutboxWrite(OutboxRecordId.New(), "external-message", [1]);
        var store = new SelectorIgnoringOutboxStore(record);
        var observer = new RecordingObserver();
        var pump = new DurableOutboxPump(store, new PermanentDetailedDispatcher(), observer);

        var count = await pump.PumpOnceAsync(
            new OutboxClaimRequest(1, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
            {
                KindSelector = OutboxKindSelector.Including(record.Kind)
            },
            TestContext.Current.CancellationToken);

        count.Should().Be(1);
        store.MarkedStates.Should().ContainSingle().Which.Should().Be(OutboxRecordState.Poisoned);
        observer.DispatchObservations.Should().ContainSingle()
            .Which.Result.Should().Be(DispatchResult.PermanentFailure);
    }

    [Fact]
    public async Task OutboxPump_DefaultClaimRequest_UsesInjectedTimeProvider()
    {
        var now = new DateTimeOffset(2026, 7, 4, 10, 15, 0, TimeSpan.Zero);
        var store = new CapturingOutboxStore();
        var pump = new DurableOutboxPump(
            store,
            new FakeMessageDispatcher(),
            timeProvider: new FixedTimeProvider(now));

        await pump.PumpOnceAsync(10, TestContext.Current.CancellationToken);

        store.CapturedRequest.Should().NotBeNull();
        store.CapturedRequest!.MaxCount.Should().Be(10);
        store.CapturedRequest.ClaimedAt.Should().Be(now);
        store.CapturedRequest.LeaseDuration.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task InMemoryProvider_DefaultClaimRequest_UsesInjectedTimeProvider()
    {
        var initial = new DateTimeOffset(2026, 7, 4, 10, 15, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(initial);
        var recordId = OutboxRecordId.New();
        var store = new InMemoryWorkflowProvider(clock);
        await store.AppendAsync(Batch(recordId), TestContext.Current.CancellationToken);

        var first = await store.ClaimAsync(1, TestContext.Current.CancellationToken);
        clock.SetUtcNow(initial.AddMinutes(4));
        var stillLeased = await store.ClaimAsync(1, TestContext.Current.CancellationToken);
        clock.SetUtcNow(initial.AddMinutes(6));
        var reclaimed = await store.ClaimAsync(1, TestContext.Current.CancellationToken);

        first.Should().ContainSingle(record => record.OutboxRecordId == recordId);
        stillLeased.Should().BeEmpty();
        reclaimed.Should().ContainSingle(record => record.OutboxRecordId == recordId);
    }

    [Fact]
    public async Task OutboxPump_RetryableFailure_LeavesRecordRetryable()
    {
        var recordId = OutboxRecordId.New();
        var store = new InMemoryWorkflowProvider();
        await store.AppendAsync(Batch(recordId), TestContext.Current.CancellationToken);
        var dispatcher = new FakeMessageDispatcher(DispatchResult.RetryableFailure);
        var pump = new DurableOutboxPump(store, dispatcher);

        await pump.PumpOnceAsync(10, TestContext.Current.CancellationToken);
        var state = await store.GetStateAsync(recordId, TestContext.Current.CancellationToken);

        state.Value.Should().Be(OutboxRecordState.Retryable);
    }

    [Fact]
    public async Task OutboxPump_PermanentFailure_MarksPoisoned()
    {
        var recordId = OutboxRecordId.New();
        var store = new InMemoryWorkflowProvider();
        await store.AppendAsync(Batch(recordId), TestContext.Current.CancellationToken);
        var dispatcher = new FakeMessageDispatcher(DispatchResult.PermanentFailure);
        var pump = new DurableOutboxPump(store, dispatcher);

        await pump.PumpOnceAsync(10, TestContext.Current.CancellationToken);
        var state = await store.GetStateAsync(recordId, TestContext.Current.CancellationToken);

        state.Value.Should().Be(OutboxRecordState.Poisoned);
    }

    [Fact]
    public async Task OutboxPump_DispatcherThrows_MarksRecordRetryable()
    {
        var recordId = OutboxRecordId.New();
        var store = new InMemoryWorkflowProvider();
        await store.AppendAsync(Batch(recordId), TestContext.Current.CancellationToken);
        var pump = new DurableOutboxPump(store, new ThrowingDispatcher());

        var count = await pump.PumpOnceAsync(10, TestContext.Current.CancellationToken);
        var state = await store.GetStateAsync(recordId, TestContext.Current.CancellationToken);

        count.Should().Be(0);
        state.Value.Should().Be(OutboxRecordState.Retryable);
    }

    [Fact]
    [Trait("AC", "OB-010")]
    public async Task OutboxPump_NotifiesObserverAfterPumpCycle()
    {
        var first = OutboxRecordId.New();
        var second = OutboxRecordId.New();
        var store = new InMemoryWorkflowProvider();
        await store.AppendAsync(
            new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(InstanceId.Parse(Guid.CreateVersion7().ToString())),
                ExpectedVersion = StreamVersion.Empty,
                OutboxRecords =
                [
                    new OutboxWrite(first, "status", [1]),
                    new OutboxWrite(second, "external-message", [2])
                ]
            },
            TestContext.Current.CancellationToken);
        var observer = new RecordingObserver();
        var pump = new DurableOutboxPump(
            store,
            new FakeMessageDispatcher(DispatchResult.Success, DispatchResult.RetryableFailure),
            observer);

        await pump.PumpOnceAsync(10, TestContext.Current.CancellationToken);

        observer.Observations.Should().ContainSingle()
            .Which.Should().Be(new OutboxPumpObservation(
                ClaimedCount: 2,
                DispatchAttemptCount: 2,
                SuccessCount: 1,
                RetryableFailureCount: 1,
                PermanentFailureCount: 0));
    }

    [Fact]
    [Trait("AC", "OB-011")]
    public async Task OutboxPump_ObserverThrows_DoesNotChangeDispatchOutcome()
    {
        var recordId = OutboxRecordId.New();
        var store = new InMemoryWorkflowProvider();
        await store.AppendAsync(Batch(recordId), TestContext.Current.CancellationToken);
        var pump = new DurableOutboxPump(
            store,
            new FakeMessageDispatcher(),
            new ThrowingOutboxObserver());

        var count = await pump.PumpOnceAsync(10, TestContext.Current.CancellationToken);
        var state = await store.GetStateAsync(recordId, TestContext.Current.CancellationToken);

        count.Should().Be(1);
        state.Value.Should().Be(OutboxRecordState.Dispatched);
    }

    [Fact]
    [Trait("AC", "DU-033")]
    public async Task OutboxKindMessageDispatcher_DispatchesByKind()
    {
        var childDispatcher = new FakeMessageDispatcher();
        var lifecycleDispatcher = new FakeMessageDispatcher();
        var dispatcher = new OutboxKindMessageDispatcher(
            [
                new OutboxKindDispatcherRoute("child-start", childDispatcher),
                new OutboxKindDispatcherRoute("lifecycle-event", lifecycleDispatcher)
            ]);
        var child = new OutboxWrite(OutboxRecordId.New(), "child-start", [1]);
        var lifecycle = new OutboxWrite(OutboxRecordId.New(), "lifecycle-event", [2]);

        var childResult = await dispatcher.DispatchAsync(child, TestContext.Current.CancellationToken);
        var lifecycleResult = await dispatcher.DispatchAsync(lifecycle, TestContext.Current.CancellationToken);

        childResult.Should().Be(DispatchResult.Success);
        lifecycleResult.Should().Be(DispatchResult.Success);
        childDispatcher.Dispatched.Should().ContainSingle().Which.Should().Be(child);
        lifecycleDispatcher.Dispatched.Should().ContainSingle().Which.Should().Be(lifecycle);
    }

    [Fact]
    public async Task OutboxKindMessageDispatcher_UnknownKind_IsPermanentFailure()
    {
        var dispatcher = new OutboxKindMessageDispatcher([]);
        var record = new OutboxWrite(OutboxRecordId.New(), "missing", [1]);

        var result = await dispatcher.DispatchAsync(record, TestContext.Current.CancellationToken);

        result.Should().Be(DispatchResult.PermanentFailure);
    }

    [Fact]
    public async Task UnifiedOutbox_CarriesStatusAndExternalMessageRecords()
    {
        var store = new InMemoryWorkflowProvider();
        await store.AppendAsync(Batch(OutboxRecordId.New(), "status"), TestContext.Current.CancellationToken);
        await store.AppendAsync(
            Batch(OutboxRecordId.New(), "external-message"),
            TestContext.Current.CancellationToken);

        var claimed = await store.ClaimAsync(10, TestContext.Current.CancellationToken);

        claimed.Select(record => record.Kind).Should().BeEquivalentTo("status", "external-message");
    }

    private static ProviderCommitBatch Batch(
        OutboxRecordId outboxRecordId,
        string kind = "status",
        StreamVersion? expectedVersion = null)
    {
        var instanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        return new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(instanceId),
            ExpectedVersion = expectedVersion ?? StreamVersion.Empty,
            Events =
            [
                new WorkflowStartedEvent
                {
                    EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                    InstanceId = instanceId,
                    CommandId = CommandId.New(),
                    CausationId = CausationId.New(),
                    OccurredAt = DateTimeOffset.UtcNow,
                    DefinitionId = DefinitionId.New(),
                    DefinitionVersion = DefinitionVersion.Initial
                }
            ],
            OutboxRecords = [new OutboxWrite(outboxRecordId, kind, [1])]
        };
    }

    private sealed class ThrowingDispatcher : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("transport unavailable");
        }
    }

    private sealed class RecordingObserver : IOutboxPumpObserver
    {
        internal List<OutboxPumpObservation> Observations { get; } = [];

        internal List<OutboxDispatchObservation> DispatchObservations { get; } = [];

        public ValueTask OnDispatchCompletedAsync(
            OutboxDispatchObservation observation,
            CancellationToken cancellationToken)
        {
            DispatchObservations.Add(observation);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnPumpCompletedAsync(
            OutboxPumpObservation observation,
            CancellationToken cancellationToken)
        {
            Observations.Add(observation);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingOutboxObserver : IOutboxPumpObserver
    {
        public ValueTask OnPumpCompletedAsync(
            OutboxPumpObservation observation,
            CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("telemetry sink unavailable");
        }
    }

    private sealed class CapturingOutboxStore : IWorkflowOutboxStore
    {
        public OutboxClaimRequest? CapturedRequest { get; private set; }

        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
            OutboxClaimRequest request,
            CancellationToken cancellationToken)
        {
            CapturedRequest = request;
            return Task.FromResult<IReadOnlyList<OutboxWrite>>([]);
        }

        public Task<Option<OutboxRecordState>> GetStateAsync(
            OutboxRecordId outboxRecordId,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<bool> MarkAsync(
            OutboxRecordId outboxRecordId,
            int dispatchAttempt,
            OutboxRecordState state,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }

        public Task<bool> MarkPoisonedAsync(
            OutboxRecordId outboxRecordId, int dispatchAttempt, string code, string? detail, CancellationToken cancellationToken) =>
            MarkAsync(outboxRecordId, dispatchAttempt, OutboxRecordState.Poisoned, cancellationToken);

        public Task<bool> ReleaseAsync(OutboxRecordId outboxRecordId, int dispatchAttempt, CancellationToken cancellationToken)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class SelectorIgnoringOutboxStore(params OutboxWrite[] records) : IWorkflowOutboxStore
    {
        public OutboxClaimRequest? CapturedRequest { get; private set; }

        public OutboxRecordId? FailMark { get; init; }
        public List<OutboxRecordId> Released { get; } = [];

        public List<OutboxRecordState> MarkedStates { get; } = [];

        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
            int maxCount,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(
            OutboxClaimRequest request,
            CancellationToken cancellationToken)
        {
            CapturedRequest = request;
            return Task.FromResult<IReadOnlyList<OutboxWrite>>(records);
        }

        public Task<Option<OutboxRecordState>> GetStateAsync(
            OutboxRecordId outboxRecordId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> MarkAsync(
            OutboxRecordId outboxRecordId,
            int dispatchAttempt,
            OutboxRecordState state,
            CancellationToken cancellationToken)
        {
            if (outboxRecordId == FailMark) throw new IOException("Lost acknowledgement.");
            MarkedStates.Add(state);
            return Task.FromResult(true);
        }

        public Task<bool> MarkPoisonedAsync(
            OutboxRecordId outboxRecordId, int dispatchAttempt, string code, string? detail, CancellationToken cancellationToken) =>
            MarkAsync(outboxRecordId, dispatchAttempt, OutboxRecordState.Poisoned, cancellationToken);

        public Task<bool> ReleaseAsync(OutboxRecordId outboxRecordId, int dispatchAttempt, CancellationToken cancellationToken)
        {
            Released.Add(outboxRecordId);
            return Task.FromResult(true);
        }
    }

    private sealed class PermanentDetailedDispatcher :
        IMessageDispatcher,
        IDetailedOutboxMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(
            OutboxWrite record,
            CancellationToken cancellationToken) =>
            Task.FromResult(DispatchResult.PermanentFailure);

        public Task<OutboxDispatchOutcome> DispatchDetailedAsync(
            OutboxWrite record,
            CancellationToken cancellationToken) =>
            Task.FromResult(new OutboxDispatchOutcome(
                DispatchResult.PermanentFailure,
                "destination-rejected",
                "destination is unavailable"));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return utcNow;
        }
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset utcNow;

        public MutableTimeProvider(DateTimeOffset utcNow)
        {
            this.utcNow = utcNow;
        }

        public void SetUtcNow(DateTimeOffset value)
        {
            utcNow = value;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return utcNow;
        }
    }
}
