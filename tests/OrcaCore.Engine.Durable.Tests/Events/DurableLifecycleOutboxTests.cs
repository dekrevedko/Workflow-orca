using System.Text.Json;
using AwesomeAssertions;
using OrcaCore.Abstractions.Errors;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Serialization;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Outbox;
using OrcaCore.Engine.Durable.Tests.Support;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Events;

public sealed class DurableLifecycleOutboxTests
{
    private static readonly InstanceId Id = InstanceId.Parse(Guid.NewGuid().ToString());
    private static readonly InstanceId Parent = InstanceId.Parse(Guid.NewGuid().ToString());
    private static readonly InstanceId Root = InstanceId.Parse(Guid.NewGuid().ToString());
    private static readonly DefinitionId Definition = DefinitionId.New();
    private static readonly CommandId Command = CommandId.New();
    private static readonly CausationId Cause = CausationId.New();
    private static readonly WaitId Wait = WaitId.Parse(Guid.NewGuid().ToString());
    private static readonly TimerId Timer = TimerId.New();
    private static readonly CorrelationId Correlation = CorrelationId.Create("D06-one");
    private static readonly StepOperationId Operation = StepOperationId.Parse(Guid.NewGuid().ToString());
    private static readonly DateTimeOffset At = new(2033, 2, 3, 4, 5, 6, TimeSpan.Zero);

    [Theory]
    [InlineData("started", "InstanceStarted")]
    [InlineData("request", "InstanceCancellationRequested")]
    [InlineData("wait", "InstanceSuspended")]
    [InlineData("wake", "InstanceResumed")]
    [InlineData("timer", "InstanceSuspended")]
    [InlineData("fired", "InstanceResumed")]
    [InlineData("step", "StepCompleted")]
    [InlineData("failure", "StepFailed")]
    [InlineData("rollover", "InstanceContinuedAsNew")]
    [InlineData("park", "InstanceParked")]
    [InlineData("unpark", "InstanceUnparked")]
    [InlineData("completed", "InstanceCompleted")]
    [InlineData("completed_pair", "InstanceCompleted")]
    [InlineData("terminal_Completed", "InstanceCompleted")]
    [InlineData("terminal_Failed", "InstanceFailed")]
    [InlineData("terminal_Cancelled", "InstanceCancelled")]
    [InlineData("terminal_Terminated", "InstanceTerminated")]
    [InlineData("terminal_TimedOut", "InstanceTimedOut")]
    [InlineData("structured", "StepFailed")]
    [InlineData("yield", "")]
    public void CommittedFactWire_PreservesMappingPositionAndCommandIdentity(string scenario, string expected)
    {
        var started = Fact("started");
        var seed = new List<WorkflowEvent>();
        if (scenario != "started") seed.Add(started);
        if (scenario == "wake") seed.Add(Fact("wait"));
        if (scenario == "fired") seed.Add(Fact("timer"));
        if (scenario == "unpark") seed.Add(Fact("park"));
        var aggregate = DurableWorkflowAggregate.Rehydrate(Id, null, seed);
        var target = Fact(scenario);
        var facts = new List<WorkflowEvent>();
        if (scenario != "started") facts.Add(Fact("yield") with { CommandId = CommandId.New() });
        facts.Add(target);
        if (scenario == "completed_pair") facts.Add(Fact("terminal_Completed"));
        var context = new DurableLifecyclePublicationContext(Operation, 4,
            scenario == "structured" ? Command : null, scenario == "structured" ? Id : null,
            scenario == "structured" ? "root/D06-step" : null, scenario == "structured" ? "D06 exact error" : null);
        var batch = new DurableCommitMaterializer().CreateBatch(Id, aggregate.StreamVersion, new DurableDecision(facts), aggregate, null, context);
        var records = batch.OutboxRecords.Where(row => row.Kind == "workflow-lifecycle-v1").ToArray();
        if (scenario == "yield") { records.Should().BeEmpty("[D06.lifecycle.bookkeeping] ordinary position moves are not step failures"); return; }
        var row = records.Should().ContainSingle("[D06.lifecycle.atomic] each significant fact has one committed publication").Which;
        using var json = JsonDocument.Parse(row.Payload); var value = json.RootElement;
        value.GetProperty("version").GetInt32().Should().Be(1);
        value.GetProperty("publicationId").GetString().Should().Be(row.OutboxRecordId.ToString());
        value.GetProperty("lifecycleName").GetString().Should().Be(expected, "[D06.lifecycle.mapping] lifecycle names follow the decided significant-event contract");
        value.GetProperty("sourceEventId").GetString().Should().Be(target.EventId.Value, "[D06.lifecycle.source] publication refers to its actual source fact");
        value.GetProperty("sourceEventType").GetString().Should().Be(WorkflowEventCodec.ToEventType(target));
        value.GetProperty("sourceStreamVersion").GetInt64().Should().Be(seed.Count + (scenario == "started" ? 1 : 2), "[D06.lifecycle.position] unmapped facts still advance the persisted source position");
        value.GetProperty("commitStreamVersion").GetInt64().Should().Be(seed.Count + facts.Count);
        value.GetProperty("instanceId").GetString().Should().Be(Id.ToString());
        value.GetProperty("definitionId").GetString().Should().Be(Definition.ToString(), "[D06.lifecycle.binding] use committed start binding");
        value.GetProperty("definitionVersion").GetInt32().Should().Be(2);
        value.GetProperty("parentInstanceId").GetString().Should().Be(Parent.ToString()); value.GetProperty("rootInstanceId").GetString().Should().Be(Root.ToString());
        value.GetProperty("commandId").GetString().Should().Be(Command.ToString()); value.GetProperty("causationId").GetString().Should().Be(Cause.ToString());
        value.GetProperty("occurredAt").GetDateTimeOffset().Should().Be(At);
        if (scenario.StartsWith("terminal_", StringComparison.Ordinal)) value.GetProperty("committedStatus").GetString().Should().Be(scenario[9..]);
        if (scenario is "completed" or "completed_pair") value.GetProperty("committedStatus").GetString().Should().Be("Completed");
        if (scenario is "failure" or "park" or "structured" || scenario.StartsWith("terminal_", StringComparison.Ordinal))
            value.GetProperty("errorSummary").GetString().Should().Be("D06 exact error", "[D06.lifecycle.error] retain factual failure diagnostics");
        if (expected is "StepCompleted" or "StepFailed")
        {
            value.GetProperty("stepPath").GetString().Should().Be("root/D06-step");
            value.GetProperty("stepOperationId").GetString().Should().Be(Operation.ToString(), "[D06.lifecycle.step-identity] explicit command identity survives materialization");
            value.GetProperty("attemptNumber").GetInt32().Should().Be(4);
        }
        else value.GetProperty("stepOperationId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static WorkflowEvent Fact(string scenario) => scenario switch
    {
        "started" => new WorkflowStartedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, DefinitionId = Definition, DefinitionVersion = new(2) },
        "request" => new WorkflowCancellationRequestedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root },
        "wait" => new WorkflowWaitRegisteredEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, WaitId = Wait, EventName = "D06-event", CorrelationId = Correlation },
        "wake" => new WorkflowWaitMatchedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, WaitId = Wait, MatchedEventId = EventId.Create("D06-inbound") },
        "timer" => new WorkflowTimerScheduledEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, TimerId = Timer, FireAt = At.AddMinutes(1), WakeupName = "D06-delay" },
        "fired" => new WorkflowTimerFiredEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, TimerId = Timer },
        "step" => new WorkflowStepCompletedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, StepPath = "root/D06-step" },
        "failure" => new WorkflowStepFailedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, StepPath = "root/D06-step", ErrorSummary = "D06 exact error" },
        "rollover" => new WorkflowContinuedAsNewEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, PreviousStreamVersion = new(1), Generation = 1 },
        "park" => new WorkflowParkedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, Reason = Enum.GetValues<DurableParkReason>()[0], ErrorSummary = "D06 exact error", FailedAttemptCount = 2 },
        "unpark" => new WorkflowUnparkedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root },
        "completed" => new WorkflowCompletedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, OutcomeName = "D06-done" },
        "completed_pair" => new WorkflowCompletedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, OutcomeName = "D06-done" },
        "terminal_Completed" => new WorkflowTerminalEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, Status = WorkflowInstanceStatus.Completed, ErrorSummary = "D06 exact error" },
        "terminal_Failed" => new WorkflowTerminalEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, Status = WorkflowInstanceStatus.Failed, ErrorSummary = "D06 exact error" },
        "terminal_Cancelled" => new WorkflowTerminalEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, Status = WorkflowInstanceStatus.Cancelled, ErrorSummary = "D06 exact error" },
        "terminal_Terminated" => new WorkflowTerminalEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, Status = WorkflowInstanceStatus.Terminated, ErrorSummary = "D06 exact error" },
        "terminal_TimedOut" => new WorkflowTerminalEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root, Status = WorkflowInstanceStatus.TimedOut, ErrorSummary = "D06 exact error" },
        "structured" => new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root },
        "yield" => new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id, CommandId = Command, CausationId = Cause, OccurredAt = At, ParentInstanceId = Parent, RootInstanceId = Root },
        _ => throw new ArgumentException("Unknown D06 fact")
    };

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("branch")]
    [InlineData("item")]
    public async Task ActualProducer_CarriesCommittedNamedStepIdentityIncludingStructuredFailure(string mode)
    {
        var token = TestContext.Current.CancellationToken; var recorder = new Recorder(mode != "success");
        using var services = new ServiceCollection().AddSingleton(recorder).AddTransient<Body>().BuildServiceProvider();
        using var store = new DurableTestStore(new Clock()); var batches = new List<ProviderCommitBatch>();
        store.BeforeAppend = (batch, _) => { batches.Add(batch with { OutboxRecords = batch.OutboxRecords.Select(r => r with { Payload = r.Payload.ToArray() }).ToArray() }); return Task.CompletedTask; };
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(store), new DurableDefinitionRegistry(100, services), new Clock(), new DurableDriverBudget(100, TimeSpan.FromMinutes(1)), projectionStore: store);
        var incoming = WorkflowEventContract.Create(EventName.Create("D06-wire"), EventContractVersion.Initial);
        var root = Workflow.Durable<State>(DefinitionId.New(), new DefinitionVersion(2)).Init<string>(_ => new State())
            .Wait(incoming, _ => Correlation, TimeSpan.FromHours(1));
        DurableWorkflowDefinition<string> definition = mode switch
        {
            "branch" => root.Parallel<int>(branches => branches.Branch(AuthoredBranchId.Create("one"), _ => new State(),
                branch => branch.Then<Body>().WithStepTimeout(TimeSpan.FromHours(1)).WithRetry(1).Return(state => state.Value.Value)))
                .WhenAllOutcomes((parent, _) => parent.Value).End().Build(),
            "item" => root.ForEach<int, State, int>(_ => [1], ForEachOptions.Create(1), _ => new State(),
                item => item.Then<Body>().WithStepTimeout(TimeSpan.FromHours(1)).WithRetry(1).Return(state => state.Value.Value))
                .WhenAllOutcomes((parent, _) => parent.Value).End().Build(),
            _ => root.Then<Body>().WithStepTimeout(TimeSpan.FromHours(1)).WithRetry(1).End().Build()
        };
        runtime.RegisterDefinition(definition);
        var started = await runtime.StartOrGetAsync<string, State>(Guid.NewGuid().ToString(), definition.DefinitionId, definition.DefinitionVersion, "input", token);
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store);
        _ = await ingress.AcceptAsync(WorkflowInboundEvent.Create(incoming, EventId.Create(Guid.NewGuid().ToString()), Correlation, null, At.AddMinutes(-1), new WorkflowEventRoute.Direct(started.InstanceId)), token);
        for (var n = 0; n < 30 && !(await new DurableAggregateLoader(store).LoadAsync(started.InstanceId, token)).IsTerminal; n++) await runtime.DriveAsync(started.InstanceId, token);
        var aggregate = await new DurableAggregateLoader(store).LoadAsync(started.InstanceId, token);
        aggregate.IsTerminal.Should().BeTrue(); aggregate.Status.Should().Be(mode == "failure" ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.Completed);
        recorder.Entries.Should().ContainSingle();
        var history = await store.LoadTailAsync(new WorkflowStreamId(started.InstanceId), StreamVersion.Empty, token);
        var claimed = await store.ClaimAsync(new OutboxClaimRequest(100, At.AddDays(1), TimeSpan.FromMinutes(1)) { KindSelector = OutboxKindSelector.Including("workflow-lifecycle-v1") }, token);
        // Derive the required publications from committed facts independently of emitted rows.
        var expectedSources = history.Where(fact => fact is WorkflowStartedEvent or WorkflowWaitRegisteredEvent or
            WorkflowWaitMatchedEvent or WorkflowTimerScheduledEvent or WorkflowTimerFiredEvent or WorkflowStepCompletedEvent or
            WorkflowStepFailedEvent or WorkflowCompletedEvent || fact is WorkflowTerminalEvent { Status: not WorkflowInstanceStatus.Completed })
            .Select(fact => fact.EventId.Value).ToList();
        if (mode is "branch" or "item")
        {
            var failureBatch = batches.First(batch => batch.Checkpoint is { ContentType: DurableExecutionEnvelopeV2.ContentType } checkpoint &&
                DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers.Any(fiber => fiber.Failure?.Message.Contains("D06 business failure", StringComparison.Ordinal) == true));
            expectedSources.Add(failureBatch.Events.OfType<WorkflowExecutionPositionChangedEvent>().Should().ContainSingle().Which.EventId.Value);
        }
        var actualSources = claimed.Select(row => { using var json = JsonDocument.Parse(row.Payload); return json.RootElement.GetProperty("sourceEventId").GetString(); }).ToArray();
        actualSources.Should().OnlyHaveUniqueItems();
        actualSources.Should().BeEquivalentTo(expectedSources, "[D06.lifecycle.coverage] every significant committed source fact has exactly one publication");
        var stepRows = new List<OutboxWrite>();
        foreach (var row in claimed)
        {
            using var json = JsonDocument.Parse(row.Payload); var value = json.RootElement;
            var source = value.GetProperty("sourceEventId").GetString(); var sourceIndex = history.Select(v => v.EventId.Value).ToList().IndexOf(source!);
            sourceIndex.Should().BeGreaterThanOrEqualTo(0); value.GetProperty("sourceStreamVersion").GetInt64().Should().Be(sourceIndex + 1);
            var owner = batches.Single(b => b.OutboxRecords.Any(r => r.OutboxRecordId == row.OutboxRecordId));
            var sourceFact = owner.Events.Should().ContainSingle(fact => fact.EventId.Value == source,
                "[D06.lifecycle.owner] source fact and publication belong to the same provider commit").Which;
            value.GetProperty("sourceEventType").GetString().Should().Be(WorkflowEventCodec.ToEventType(sourceFact));
            value.GetProperty("commandId").GetString().Should().Be(sourceFact.CommandId.ToString());
            value.GetProperty("causationId").GetString().Should().Be(sourceFact.CausationId.ToString());
            value.GetProperty("occurredAt").GetDateTimeOffset().Should().Be(sourceFact.OccurredAt);
            value.GetProperty("commitStreamVersion").GetInt64().Should().Be(owner.ExpectedVersion.Value + owner.Events.Count);
            var projection = owner.ProjectionOperations.LastOrDefault(p => p.InstanceSnapshot != null)?.InstanceSnapshot;
            if (projection is not null) value.GetProperty("committedStatus").GetString().Should().Be(projection.Status.ToString());
            if (value.GetProperty("lifecycleName").GetString() is "StepCompleted" or "StepFailed" &&
                value.GetProperty("stepOperationId").GetString() == recorder.Entries.Single().Operation) stepRows.Add(row);
        }
        var stepRow = stepRows.Should().ContainSingle("[D06.lifecycle.structured] actual branch/item failure must publish its real committed position fact").Which;
        using var stepJson = JsonDocument.Parse(stepRow.Payload); var step = stepJson.RootElement;
        step.GetProperty("stepOperationId").GetString().Should().Be(recorder.Entries.Single().Operation, "[D06.lifecycle.step-identity] publication identity comes from the invoked command");
        step.GetProperty("attemptNumber").GetInt32().Should().Be(recorder.Entries.Single().Attempt);
        step.GetProperty("lifecycleName").GetString().Should().Be(mode == "success" ? "StepCompleted" : "StepFailed");
        if (mode is "branch" or "item")
        {
            step.GetProperty("sourceEventType").GetString().Should().Be("WorkflowExecutionPositionChangedEvent");
            step.GetProperty("committedStatus").GetString().Should().NotBe("Failed"); step.GetProperty("errorSummary").GetString().Should().Contain("D06 business failure");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionReplyLoss_ReplaysExactCommittedPublicationWithoutDuplicating(bool afterApply)
    {
        var token = TestContext.Current.CancellationToken; using var store = new DurableTestStore(new Clock()); var processor = new DurableCommandProcessor(store);
        await processor.ProcessAsync(new StartWorkflowCommand { CommandId = CommandId.New(), InstanceId = Id, RequestedAt = At, DefinitionId = Definition, DefinitionVersion = new(2) }, token);
        var command = new DurableCompleteCommand(CommandId.New(), Id, At.AddSeconds(1), "D06-done"); ProviderCommitBatch? candidate = null;
        store.BeforeAppend = async (batch, ct) =>
        {
            if (!batch.Events.Any(v => v is WorkflowTerminalEvent)) return;
            candidate = batch with { OutboxRecords = batch.OutboxRecords.Select(r => r with { Payload = r.Payload.ToArray() }).ToArray() }; store.BeforeAppend = null;
            if (afterApply) (await store.AppendAsync(batch, ct)).IsSuccess.Should().BeTrue();
            throw new IOException("D06 lost completion reply");
        };
        await Assert.ThrowsAsync<IOException>(() => processor.ProcessAsync(command, token));
        var proposed = candidate!.OutboxRecords.Where(r => r.Kind == "workflow-lifecycle-v1").Should().ContainSingle().Which;
        (await store.GetStateAsync(proposed.OutboxRecordId, token)).HasValue.Should().Be(afterApply);
        var replacement = new DurableCommandProcessor(store);
        await replacement.ProcessAsync(command, token); await replacement.ProcessAsync(command, token);
        var records = await store.ClaimAsync(new OutboxClaimRequest(100, At.AddDays(1), TimeSpan.FromMinutes(1)) { KindSelector = OutboxKindSelector.Including("workflow-lifecycle-v1") }, token);
        records.Should().HaveCount(2, "[D06.lifecycle.replay] start plus one completion, without replay duplicates");
        var completed = records.Single(row => LifecycleName(row) == "InstanceCompleted");
        if (afterApply) { completed.OutboxRecordId.Should().Be(proposed.OutboxRecordId); completed.Payload.Should().Equal(proposed.Payload); }
        var facts = await store.LoadTailAsync(new WorkflowStreamId(Id), StreamVersion.Empty, token); facts.OfType<WorkflowCompletedEvent>().Should().ContainSingle(); facts.OfType<WorkflowTerminalEvent>().Should().ContainSingle();
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("cancel")]
    [InlineData("plain-permanent")]
    [InlineData("detailed")]
    [InlineData("detailed-no-code")]
    [InlineData("other-kind")]
    public async Task InternalDispatch_PreservesIdentityReleaseAndPoisonDetails(string mode)
    {
        var token = TestContext.Current.CancellationToken; using var store = new DurableTestStore(new Clock());
        var processor = new DurableCommandProcessor(store);
        await processor.ProcessAsync(new StartWorkflowCommand { CommandId = CommandId.New(), InstanceId = Id, RequestedAt = At, DefinitionId = Definition, DefinitionVersion = new(2) }, token);
        var kind = mode == "other-kind" ? "D06-other-internal" : "workflow-lifecycle-v1";
        if (mode == "other-kind") (await store.AppendAsync(new ProviderCommitBatch { StreamId = new(Id), ExpectedVersion = new(1), OutboxRecords = [new OutboxWrite(OutboxRecordId.New(), kind, [1, 2, 3])] }, token)).IsSuccess.Should().BeTrue();
        var baseline = (await store.ClaimAsync(new OutboxClaimRequest(1, At, TimeSpan.FromMinutes(1)) { KindSelector = OutboxKindSelector.Including(kind) }, token)).Should().ContainSingle().Which;
        await store.ReleaseAsync(baseline.OutboxRecordId, baseline.DispatchAttempt, token);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token); var calls = new List<OutboxWrite>();
        Task<DispatchResult> Dispatch(OutboxWrite row, CancellationToken ct)
        {
            calls.Add(row with { Payload = row.Payload.ToArray() });
            if (mode == "cancel") { caller.Cancel(); throw new OperationCanceledException(caller.Token); }
            return Task.FromResult(mode == "retry" ? calls.Count == 1 ? DispatchResult.RetryableFailure : DispatchResult.Success : DispatchResult.PermanentFailure);
        }
        IMessageDispatcher dispatcher = mode.StartsWith("detailed", StringComparison.Ordinal)
            ? new Detailed((row, _) => { calls.Add(row); return Task.FromResult(new OutboxDispatchOutcome(DispatchResult.PermanentFailure, mode == "detailed" ? "D06-own-code" : null, "D06 own detail")); })
            : new Plain(Dispatch);
        var pump = new DurableOutboxPump(store, dispatcher, timeProvider: new Clock()); var request = new OutboxClaimRequest(100, At, TimeSpan.FromMinutes(1)) { KindSelector = OutboxKindSelector.Including(kind) };
        if (mode == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump.PumpOnceAsync(request, caller.Token));
            (await store.GetStateAsync(baseline.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Retryable, "[D06.lifecycle.cancel] release actual claimed lifecycle work");
        }
        else
        {
            await pump.PumpOnceAsync(request, token);
            if (mode == "retry")
            {
                (await store.GetStateAsync(baseline.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Retryable); await pump.PumpOnceAsync(request, token);
                (await store.GetStateAsync(baseline.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Dispatched);
            }
            else
            {
                var poisoned = (await store.GetDispatchSnapshotAsync(baseline.OutboxRecordId, token)).Value;
                poisoned.State.Should().Be(OutboxRecordState.Poisoned);
                poisoned.PoisonCode.Should().Be(mode == "other-kind" ? null : mode == "detailed" ? "D06-own-code" : "lifecycle-dispatch-permanent-failure", "[D06.lifecycle.poison] stable lifecycle diagnostics preserve detailed outcomes and other kinds");
                poisoned.PoisonDetail.Should().Be(mode == "other-kind" ? null : mode.StartsWith("detailed", StringComparison.Ordinal) ? "D06 own detail" : "The internal lifecycle dispatcher reported a permanent failure.", "[D06.lifecycle.poison-detail] supplied details survive the lifecycle fallback");
            }
        }
        calls.Should().NotBeEmpty(); calls.Select(r => r.OutboxRecordId).Should().OnlyContain(id => id == baseline.OutboxRecordId);
        foreach (var row in calls) row.Payload.Should().Equal(baseline.Payload, "[D06.lifecycle.retry] retries dispatch the same committed bytes");
        calls.Select(r => r.DispatchAttempt).Should().Equal(Enumerable.Range(baseline.DispatchAttempt + 1, calls.Count));
    }

    private static string? LifecycleName(OutboxWrite row)
    { using var json = JsonDocument.Parse(row.Payload); return json.RootElement.GetProperty("lifecycleName").GetString(); }

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => At; }
    private sealed class State { public int Value { get; set; } }
    private sealed record Entry(string Operation, int Attempt);
    private sealed class Recorder(bool fail) { internal bool Fail => fail; internal List<Entry> Entries { get; } = []; }
    private sealed class Body(Recorder recorder) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            recorder.Entries.Add(new(context.Execution.OperationId.ToString(), context.Execution.AttemptNumber)); context.State.Value = 9;
            return ValueTask.FromResult<StepResult>(recorder.Fail ? new StepResult.Failed(new WorkflowLifecycleException("D06 business failure")) : new StepResult.Completed());
        }
    }
    private sealed class Plain(Func<OutboxWrite, CancellationToken, Task<DispatchResult>> dispatch) : IMessageDispatcher
    { public Task<DispatchResult> DispatchAsync(OutboxWrite row, CancellationToken token) => dispatch(row, token); }
    private sealed class Detailed(Func<OutboxWrite, CancellationToken, Task<OutboxDispatchOutcome>> dispatch) : IMessageDispatcher, IDetailedOutboxMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite row, CancellationToken token) => throw new InvalidOperationException("Detailed dispatch must be used");
        public Task<OutboxDispatchOutcome> DispatchDetailedAsync(OutboxWrite row, CancellationToken token) => dispatch(row, token);
    }
}
