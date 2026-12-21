using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Building;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;
using DurableEvent = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.ProviderCertification;

public static class DurableContinuationCertification
{
    public enum Schedule { Takeover, AckBeforeApply, AckAfterApply, ExpiredWithoutReclaim,
        ChangedPositionPark, ChangedPositionBackoff, SamePositionPark, SamePositionBackoff,
        ChangedTailTimer, SamePositionBookkeeping, OwnProgressFailure, RetryMarkLostReply, StaleSuccessReset, StaleSuccessResetSameCheckpoint }
    public sealed class Schedules : TheoryData<Schedule> { public Schedules() => AddRange(Enum.GetValues<Schedule>()); }
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(60).AddSeconds(10);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed record Observation(string Actor, string Operation, int Attempt);
    private sealed record Counter(string Actor, ConcurrentQueue<Observation> Calls);
    private sealed class CountingStep(Counter counter) : IStep<string>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
        {
            counter.Calls.Enqueue(new(counter.Actor, context.Execution.OperationId.ToString(), context.Execution.AttemptNumber));
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
    private sealed class FollowingStep(Counter counter) : IStep<string>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
        {
            counter.Calls.Enqueue(new(counter.Actor, context.Execution.OperationId.ToString(), context.Execution.AttemptNumber));
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
    private sealed class Actor : IDisposable
    {
        internal Actor(IProviderCertificationFixture fixture, DurableWorkflowDefinition<string> definition, Clock clock,
            string name, ConcurrentQueue<Observation> calls, int budget, int threshold)
        {
            Fixture = fixture;
            EventStoreCertificationTests.SetClaimClock(fixture.OutboxStore, clock.GetUtcNow);
            Services = new ServiceCollection().AddSingleton(new Counter(name, calls)).AddTransient<CountingStep>()
                .AddTransient<FollowingStep>().BuildServiceProvider();
            Port = new DurableHandoffPortProbe(fixture)
            {
                Inner = fixture.EventStore,
                AfterCheckpointRead = async token => { if (AfterCheckpointRead is { } read) await read(token); }
            };
            Port.Append = async (batch, token) =>
            {
                Candidates.Enqueue(batch);
                if (BeforeAppend is { } before) await before(batch, token);
                var result = await fixture.EventStore.AppendAsync(batch, token);
                Appends.Enqueue((batch, result));
                return result;
            };
            // The stale-owner schedules need every sibling leased through the first
            // settlement. Use the worker protocol and require actual negotiation.
            var definitions = new DurableDefinitionRegistry(Services)
            {
                Contracts = new DurableContractBindings((IWorkflowContractCatalog)fixture.EventStore, [])
            };
            Processor = new DurableCommandProcessor(new DurableCommandRuntime(Port)
                { AuthorityPort = (IInstanceAuthorityStore)fixture.EventStore }) { Definitions = definitions };
            Runtime = new DurableWorkflowRuntime(Processor, definitions, clock,
                new DurableDriverBudget(budget, TimeSpan.FromSeconds(30)), projectionStore: fixture.ProjectionStore);
            Runtime.RegisterDefinition(definition);
            Outbox = new OutboxProbe(fixture.OutboxStore);
            Pump = new DurableContinuationPump(Outbox, Runtime, Processor, clock, threshold, inboxStore: fixture.InboxStore);
        }
        internal IProviderCertificationFixture Fixture { get; }
        internal ServiceProvider Services { get; }
        internal DurableHandoffPortProbe Port { get; }
        internal DurableCommandProcessor Processor { get; }
        internal DurableWorkflowRuntime Runtime { get; }
        internal DurableContinuationPump Pump { get; }
        internal OutboxProbe Outbox { get; }
        internal ConcurrentQueue<ProviderCommitBatch> Candidates { get; } = new();
        internal ConcurrentQueue<(ProviderCommitBatch Batch, Result<AppendEventsResult> Result)> Appends { get; } = new();
        internal Func<ProviderCommitBatch, CancellationToken, Task>? BeforeAppend { get; set; }
        internal Func<CancellationToken, Task>? AfterCheckpointRead { get; set; }
        public void Dispose() => Services.Dispose();
    }
    private sealed record Mark(OutboxRecordId Id, int Attempt, OutboxRecordState State, bool Applied);
    private sealed class OutboxProbe(IWorkflowOutboxStore inner) : IWorkflowOutboxStore, IGroupedContinuationClaims
    {
        internal ConcurrentQueue<OutboxWrite> Claims { get; } = new();
        internal ConcurrentQueue<Mark> Marks { get; } = new();
        internal Func<OutboxRecordId, int, OutboxRecordState, CancellationToken, Task<bool>>? BeforeMark { get; set; }
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int max, CancellationToken token) =>
            ClaimAsync(new OutboxClaimRequest(max, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)), token);
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            Assert.IsAssignableFrom<IGroupedContinuationClaims>(inner);
            Assert.NotNull(request.Grouping);
            var claimed = await inner.ClaimAsync(request, token);
            foreach (var row in claimed) Claims.Enqueue(row);
            return claimed;
        }
        internal async Task<bool> ApplyMark(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            var applied = await inner.MarkAsync(id, attempt, state, token);
            Marks.Enqueue(new(id, attempt, state, applied)); return applied;
        }
        public Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token) =>
            BeforeMark is { } hook ? hook(id, attempt, state, token) : ApplyMark(id, attempt, state, token);
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) => inner.GetDispatchSnapshotAsync(id, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) =>
            inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => inner.ReleaseAsync(id, attempt, token);
    }

    public static async Task RunAsync(Func<IProviderCertificationFixture> create, Schedule schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90)); var token = deadline.Token;
        var clock = new Clock(); var calls = new ConcurrentQueue<Observation>(); var actors = new List<Actor>();
        var fault = schedule is Schedule.ChangedPositionPark or Schedule.ChangedPositionBackoff or Schedule.SamePositionPark or Schedule.SamePositionBackoff
            or Schedule.ChangedTailTimer or Schedule.SamePositionBookkeeping or Schedule.OwnProgressFailure or Schedule.StaleSuccessReset or Schedule.StaleSuccessResetSameCheckpoint;
        var resetResearch = schedule is Schedule.StaleSuccessReset or Schedule.StaleSuccessResetSameCheckpoint;
        var tailChanged = schedule == Schedule.ChangedTailTimer;
        var ownProgress = schedule == Schedule.OwnProgressFailure;
        var bookkeeping = schedule == Schedule.SamePositionBookkeeping;
        var changed = schedule is Schedule.ChangedPositionPark or Schedule.ChangedPositionBackoff;
        var threshold = schedule is Schedule.ChangedPositionPark or Schedule.SamePositionPark ? 1 : 3;
        var initialized = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(value => value);
        var first = initialized.Then<CountingStep>();
        var definition = fault ? first.Then<FollowingStep>().End().Build() : first.End().Build();
        Actor New(string name, int budget = 20)
        {
            var actor = new Actor(create(), definition, clock, name, calls, budget, threshold); actors.Add(actor); return actor;
        }
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>? original = null;
        try
        {
            var seed = New("seed", 1);
            var started = await seed.Runtime.StartOrGetAsync<string, string>(Guid.NewGuid().ToString(), definition.DefinitionId,
                definition.DefinitionVersion, "input", token);
            var id = started.InstanceId; var stream = new WorkflowStreamId(id);
            Task<IReadOnlyList<DurableEvent>> History() => seed.Fixture.EventStore.LoadTailAsync(stream, StreamVersion.Empty, token);
            var checkpoint = (await seed.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value;
            var fiber = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers.Single();
            fiber.AttemptInFlight.Should().BeTrue(); fiber.RetryAttempt.Should().Be(1);
            fiber.LogicalOperationKey.Should().NotBeNullOrEmpty(); calls.Should().BeEmpty();
            var admission = seed.Appends.Single(v => v.Batch.Checkpoint?.StreamVersion == checkpoint.StreamVersion).Batch;
            var target = admission.OutboxRecords.Should().ContainSingle(o => o.Kind == OutboxKinds.Continue).Which.OutboxRecordId;
            var seedSignals = seed.Appends.SelectMany(v => v.Batch.OutboxRecords).Where(o => o.Kind == OutboxKinds.Continue)
                .Select(o => o.OutboxRecordId).ToHashSet();
            seedSignals.Should().Contain(target);
            (await seed.Fixture.OutboxStore.GetStateAsync(target, token)).Value.Should().Be(OutboxRecordState.Pending);
            var expected = new StreamVersion((await History()).Count);
            var a = New("A", resetResearch ? 1 : 20); var b = New("B", resetResearch ? 20 : fault ? 1 : 20);
            OutboxClaimRequest Request() => new(100, clock.Now, TimeSpan.FromSeconds(5))
                { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };

            if (resetResearch)
            {
                var enteredReset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var heldRead = 0;
                a.AfterCheckpointRead = async ct =>
                {
                    if (a.Appends.Any(x => x.Result.IsSuccess && x.Batch.Events.Any(e => e is WorkflowStepCompletedEvent)) &&
                        Interlocked.Exchange(ref heldRead, 1) == 0)
                    {
                        enteredReset.TrySetResult(); await release.Task.WaitAsync(ct);
                    }
                };
                original = a.Pump.PumpOnceAsync(Request(), token);
                await enteredReset.Task.WaitAsync(token);
                var p2 = (await seed.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value;
                p2.StreamVersion.Should().NotBe(checkpoint.StreamVersion);
                clock.Now = clock.Now.AddSeconds(5);
                b.BeforeAppend = (batch, _) => batch.Events.Any(e => schedule == Schedule.StaleSuccessResetSameCheckpoint
                    ? e is WorkflowExecutionPositionChangedEvent : e is WorkflowStepCompletedEvent)
                    ? Task.FromException(new IOException("D03 replacement failed at P3")) : Task.CompletedTask;
                (await b.Pump.PumpOnceAsync(Request(), token)).Should().Be(0);
                var failedPosition = await new DurableAggregateLoader(seed.Fixture.EventStore).LoadAsync(id, token);
                var p3 = (await seed.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value;
                if (schedule == Schedule.StaleSuccessResetSameCheckpoint) p3.StreamVersion.Should().Be(p2.StreamVersion);
                else p3.StreamVersion.Should().NotBe(p2.StreamVersion);
                b.Outbox.Claims.Should().ContainSingle(c => c.OutboxRecordId == target && c.DispatchAttempt == 2);
                failedPosition.ContinuationFailureCount.Should().Be(1, "[D03.cursor.replacement] acknowledged replacement admission authorizes its failure");
                failedPosition.ContinuationFailurePositionStreamVersion.Should().Be(p3.StreamVersion);
                var beforeReset = await History();
                release.TrySetResult(); (await original).Should().Be(0);
                var afterReset = await new DurableAggregateLoader(seed.Fixture.EventStore).LoadAsync(id, token);
                afterReset.ContinuationFailureCount.Should().Be(1, "[D03.reset.position] an old success cannot clear P3 failure accounting");
                afterReset.ContinuationRetryNotBefore.Should().Be(failedPosition.ContinuationRetryNotBefore);
                a.Outbox.Marks.Should().HaveCount(seedSignals.Count).And.OnlyContain(m =>
                    !m.Applied && m.Attempt == 1 && m.State == OutboxRecordState.Retryable);
                a.Outbox.Marks.Select(m => m.Id).Should().BeEquivalentTo(seedSignals);
                b.Outbox.Marks.Should().ContainSingle(m => m.Id == target && m.Attempt == 2 &&
                    m.State == OutboxRecordState.Retryable && m.Applied);
                (await seed.Fixture.OutboxStore.GetStateAsync(target, token)).Value.Should().Be(OutboxRecordState.Retryable);
                (await History()).Select(e => e.EventId).Should().Equal(beforeReset.Select(e => e.EventId));
                return;
            }
            if (schedule == Schedule.RetryMarkLostReply)
            {
                a.AfterCheckpointRead = _ => throw new IOException("D03 provider read before origin established");
                var markCalls = 0;
                a.Outbox.BeforeMark = async (record, attempt, state, ct) =>
                {
                    var applied = await a.Outbox.ApplyMark(record, attempt, state, ct);
                    if (record == target && state == OutboxRecordState.Retryable)
                    {
                        Interlocked.Increment(ref markCalls); applied.Should().BeTrue();
                        throw new IOException("D03 intentional lost retry mark reply");
                    }
                    return applied;
                };
                Func<Task> action = async () => await a.Pump.PumpOnceAsync(Request(), token);
                (await action.Should().ThrowAsync<IOException>("[D03.retry.mark-once] retry mark transport failure must propagate"))
                    .Which.Message.Should().Be("D03 intentional lost retry mark reply");
                markCalls.Should().Be(1);
                a.Outbox.Marks.Should().ContainSingle(m => m.Id == target && m.Applied);
                (await History()).OfType<WorkflowContinuationAttemptFailedEvent>().Should().BeEmpty();
                return;
            }
            if (schedule == Schedule.Takeover || fault)
            {
                var entered = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
                var once = 0;
                a.BeforeAppend = async (batch, ct) =>
                {
                    if (batch.Events.Any(e => e is WorkflowStepCompletedEvent) && Interlocked.Increment(ref once) == (ownProgress ? 2 : 1))
                    {
                        entered.TrySetResult(batch); await release.Task.WaitAsync(ct);
                        if (fault) throw new IOException("D03 delayed P1 provider failure");
                    }
                };
                original = a.Pump.PumpOnceAsync(Request(), token);
                var prepared = await entered.Task.WaitAsync(token);
                prepared.StreamId.Should().Be(stream);
                var failedCheckpoint = (await seed.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value;
                if (ownProgress)
                {
                    prepared.ExpectedVersion.Should().Be(failedCheckpoint.StreamVersion);
                    prepared.ExpectedVersion.Should().NotBe(expected);
                    calls.Should().HaveCount(2);
                    var failedFiber = DurableExecutionEnvelopeV2.Deserialize(failedCheckpoint.Payload).Fibers.Single();
                    calls.Last().Should().Be(new Observation("A", failedFiber.LogicalOperationKey!, failedFiber.RetryAttempt));
                    failedFiber.LogicalOperationKey.Should().NotBe(fiber.LogicalOperationKey);
                }
                else prepared.ExpectedVersion.Should().Be(expected);
                var path = prepared.Events.OfType<WorkflowStepCompletedEvent>().Should().ContainSingle().Which.StepPath;
                if (!ownProgress) calls.Should().ContainSingle().Which.Should().Be(new Observation("A", fiber.LogicalOperationKey!, 1));
                else calls.First().Should().Be(new Observation("A", fiber.LogicalOperationKey!, 1));
                a.Outbox.Claims.Select(c => c.OutboxRecordId).Should().BeEquivalentTo(seedSignals);
                a.Outbox.Claims.Should().OnlyContain(c => c.DispatchAttempt == 1);
                clock.Now = clock.Now.AddSeconds(4);
                if (!ownProgress) (await b.Fixture.OutboxStore.ClaimAsync(Request(), token)).Should().BeEmpty();
                IReadOnlyList<DurableEvent>? winning = null;
                if (!fault || changed || tailChanged || bookkeeping)
                    await InstanceOwnerTests.ExpireOwnerAsync(a.Fixture.EventStore, id, token);
                if (!fault || changed)
                {
                    clock.Now = clock.Now.AddSeconds(1);
                    var processed = await b.Pump.PumpOnceAsync(Request(), token);
                    processed.Should().Be(b.Outbox.Marks.Count(m => m.Applied), "[D03.processed] only applied conditional marks count");
                    b.Outbox.Claims.Select(c => c.OutboxRecordId).Should().BeEquivalentTo(seedSignals);
                    b.Outbox.Claims.Should().OnlyContain(c => c.DispatchAttempt == 2);
                    b.Outbox.Marks.Should().OnlyContain(m => m.Applied && m.Attempt == 2);
                    winning = await History();
                    winning.OfType<WorkflowStepCompletedEvent>().Should().ContainSingle().Which.StepPath.Should().Be(path);
                }
                if (tailChanged)
                {
                    // A workflow deadline would now commit the terminal position.
                    // Schedule a non-terminal wake only after A has prepared its result.
                    (await b.Processor.ProcessAsync(new ScheduleTimerCommand
                    {
                        CommandId = CommandId.New(), InstanceId = id, RequestedAt = clock.Now,
                        TimerId = new TimerId(Guid.CreateVersion7()), FireAt = clock.Now,
                        WakeupName = "D03-position-wake"
                    }, token)).Outcome.Should().Be(DurableCommandOutcome.Committed);
                    var timer = (await History()).OfType<WorkflowTimerScheduledEvent>().Single();
                    clock.Now = timer.FireAt;
                    (await b.Processor.ProcessAsync(new FireTimerCommand
                    {
                        CommandId = CommandId.New(), InstanceId = id, RequestedAt = clock.Now, TimerId = timer.TimerId
                    }, token)).Outcome.Should().Be(DurableCommandOutcome.Committed);
                    (await seed.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value.StreamVersion.Should().Be(checkpoint.StreamVersion);
                    winning = await History(); winning.OfType<WorkflowTimerFiredEvent>().Should().ContainSingle();
                    (await new DurableAggregateLoader(seed.Fixture.EventStore).LoadAsync(id, token)).ContinuationFailureCount.Should().Be(0);
                    var wakeVersion = new StreamVersion(winning.Count);
                    (await b.Processor.ProcessAsync(new DurableContinuationAttemptFailedCommand(CommandId.New(), id, clock.Now,
                        "D03 incumbent wake generation failure", checkpoint.StreamVersion, clock.Now.AddSeconds(1), wakeVersion), token))
                        .Outcome.Should().Be(DurableCommandOutcome.Committed);
                    winning = await History();
                }
                if (bookkeeping)
                {
                    (await b.Processor.ProcessAsync(new DurableContinuationAttemptFailedCommand(CommandId.New(), id, clock.Now,
                        "D03 independently recorded same-position failure", checkpoint.StreamVersion, clock.Now.AddSeconds(1), expected), token))
                        .Outcome.Should().Be(DurableCommandOutcome.Committed);
                    (await seed.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value.StreamVersion.Should().Be(checkpoint.StreamVersion);
                }
                if (fault)
                {
                    var beforeFault = await new DurableAggregateLoader(seed.Fixture.EventStore).LoadAsync(id, token);
                    var beforeCheckpoint = (await seed.Fixture.EventStore.LoadCheckpointAsync(id, token)).Value;
                    if (changed)
                    {
                        beforeCheckpoint.StreamVersion.Should().NotBe(checkpoint.StreamVersion);
                        beforeFault.IsTerminal.Should().BeFalse(); beforeFault.ParkReason.Should().BeNull();
                        beforeFault.ContinuationFailureCount.Should().Be(0);
                    }
                    release.TrySetResult(); (await original).Should().Be(0);
                    var afterFault = await new DurableAggregateLoader(seed.Fixture.EventStore).LoadAsync(id, token);
                    var after = await History();
                    if (changed || tailChanged)
                    {
                        afterFault.ContinuationFailureCount.Should().Be(beforeFault.ContinuationFailureCount, "[D03.failure.position] delayed P1 fault cannot charge healthy P2");
                        afterFault.ParkReason.Should().BeNull("[D03.failure.position] delayed P1 fault cannot park healthy P2");
                        afterFault.ContinuationRetryNotBefore.Should().Be(beforeFault.ContinuationRetryNotBefore);
                        after.Select(e => e.EventId).Should().Equal(winning!.Select(e => e.EventId));
                        var successors = b.Appends.Where(x => x.Result.IsSuccess).SelectMany(x => x.Batch.OutboxRecords)
                            .Where(o => o.Kind == OutboxKinds.Continue).ToArray();
                        successors.Should().NotBeEmpty().And.OnlyHaveUniqueItems(o => o.OutboxRecordId);
                        a.Outbox.Marks.Should().HaveCount(seedSignals.Count).And.OnlyContain(m =>
                            m.Attempt == 1 && m.State == OutboxRecordState.Retryable && m.Applied == tailChanged);
                        foreach (var successor in successors)
                            (await seed.Fixture.OutboxStore.GetStateAsync(successor.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Pending);
                    }
                    else
                    {
                        afterFault.ContinuationFailureCount.Should().Be(threshold == 1 ? 0 : bookkeeping ? 2 : 1,
                            "[D03.failure.own-progress] failure follows the last positively observed admitted position");
                        if (threshold != 1) afterFault.ContinuationFailurePositionStreamVersion.Should().Be(failedCheckpoint.StreamVersion);
                        if (threshold == 1)
                        {
                            afterFault.ParkReason.Should().Be(DurableParkReason.Poison);
                            var parked = after.OfType<WorkflowParkedEvent>().Should().ContainSingle().Which;
                            parked.PositionStreamVersion.Should().Be(checkpoint.StreamVersion); parked.FailedAttemptCount.Should().Be(1);
                            parked.ErrorSummary.Should().Contain("IOException: D03 delayed P1 provider failure");
                        }
                        else
                        {
                            afterFault.ParkReason.Should().BeNull();
                            afterFault.ContinuationRetryNotBefore.Should().Be(clock.Now.AddSeconds(bookkeeping ? 2 : 1));
                            var failures = after.OfType<WorkflowContinuationAttemptFailedEvent>().ToArray();
                            failures.Should().HaveCount(bookkeeping ? 2 : 1);
                            failures.Last().PositionStreamVersion.Should().Be(failedCheckpoint.StreamVersion);
                            failures.Last().ErrorSummary.Should().Be("IOException: D03 delayed P1 provider failure");
                            var failureBatch = Assert.Single(a.Appends, append => append.Result.IsSuccess &&
                                append.Batch.Events.Any(row => row.EventId.Equals(failures.Last().EventId))).Batch;
                            var retry = Assert.Single(failureBatch.OutboxRecords, row => row.Kind == OutboxKinds.Continue);
                            Assert.Equal(failures.Last().NextEligibleAt, DurableContinuationSignal.Deserialize(retry.Payload).NotBefore);
                            Assert.Equal(failures.Last().NextEligibleAt, retry.RetryNotBefore);
                        }
                    }
                    if (bookkeeping)
                    {
                        clock.Now = afterFault.ContinuationRetryNotBefore!.Value;
                        var current = New("current", 1);
                        (await current.Pump.PumpOnceAsync(Request(), token)).Should().BePositive("[D03.reset.observed] a current successful owner must process its valid reset");
                        var recovered = await new DurableAggregateLoader(seed.Fixture.EventStore).LoadAsync(id, token);
                        recovered.IsTerminal.Should().BeFalse();
                        recovered.ContinuationFailureCount.Should().Be(0, "[D03.reset.observed] a current successful owner must clear observed failures");
                        recovered.ContinuationRetryNotBefore.Should().BeNull();
                        recovered.ContinuationFailurePositionStreamVersion.Should().BeNull();
                        (await History()).OfType<WorkflowContinuationAttemptResetEvent>().Should().ContainSingle();
                    }
                    return;
                }
                var loserSignal = prepared.OutboxRecords.Should().ContainSingle(o => o.Kind == OutboxKinds.Continue).Which.OutboxRecordId;
                release.TrySetResult(); var oldCount = await original;
                oldCount.Should().Be(0, "[D03.processed] stale marks cannot count as processed");
                a.Outbox.Marks.Should().HaveCount(seedSignals.Count).And.OnlyContain(m => !m.Applied && m.Attempt == 1);
                var actual = a.Appends.Single(x => ReferenceEquals(x.Batch, prepared)).Result;
                actual.IsFailure.Should().BeTrue("[D03.cas] prepared old-owner completion must lose CAS");
                var versionConflict = EventStoreConflict.ExpectedVersionMismatch(expected, new StreamVersion(winning!.Count)).Error.Message;
                actual.Error.Message.Should().BeOneOf(versionConflict, InstanceAuthority.Conflict().Error.Message);
                // A fresh epoch must not inherit A's physical dispatch. Remove
                // that evidence only in the control isolating the stream CAS.
                var currentOwner = await InstanceOwnerTests.AppendFixtureAsync(seed.Fixture.EventStore,
                    prepared with { OwnerDecision = null }, token);
                currentOwner.Error.Message.Should().Be(versionConflict);
                (await seed.Fixture.OutboxStore.GetStateAsync(loserSignal, token)).HasValue.Should().BeFalse();
                (await History()).Select(e => e.EventId).Should().Equal(winning.Select(e => e.EventId));
                calls.Should().HaveCount(2).And.OnlyContain(c => c.Operation == fiber.LogicalOperationKey && c.Attempt == 1);
                calls.Select(c => c.Actor).Should().BeEquivalentTo("A", "B");
            }
            else
            {
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                a.Outbox.BeforeMark = async (record, attempt, state, ct) =>
                {
                    if (record != target || state != OutboxRecordState.Dispatched)
                        return await a.Outbox.ApplyMark(record, attempt, state, ct);
                    if (schedule == Schedule.AckAfterApply)
                        (await a.Outbox.ApplyMark(record, attempt, state, ct)).Should().BeTrue();
                    entered.TrySetResult(); await release.Task.WaitAsync(ct);
                    if (schedule == Schedule.ExpiredWithoutReclaim)
                        return await a.Outbox.ApplyMark(record, attempt, state, ct);
                    throw new IOException("D03 intentional lost mark reply");
                };
                original = a.Pump.PumpOnceAsync(Request(), token);
                await entered.Task.WaitAsync(token);
                var committed = await History(); committed.OfType<WorkflowCompletedEvent>().Should().ContainSingle();
                clock.Now = clock.Now.AddSeconds(5);
                if (schedule == Schedule.ExpiredWithoutReclaim)
                {
                    release.TrySetResult();
                    (await original).Should().Be(a.Outbox.Marks.Count(m => m.Applied));
                    a.Outbox.Marks.Single(m => m.Id == target).Applied.Should().BeFalse();
                    (await b.Pump.PumpOnceAsync(Request(), token)).Should().Be(b.Outbox.Marks.Count(m => m.Applied));
                    b.Outbox.Marks.Should().ContainSingle(m => m.Id == target && m.Attempt == 2 && m.Applied);
                }
                else
                {
                    (await seed.Fixture.OutboxStore.GetStateAsync(target, token)).Value.Should().Be(
                        schedule == Schedule.AckBeforeApply ? OutboxRecordState.Claimed : OutboxRecordState.Dispatched);
                    release.TrySetResult();
                    var failure = await Assert.ThrowsAsync<IOException>(async () => await original);
                    failure.Message.Should().Be("D03 intentional lost mark reply");
                    var repaired = await b.Pump.PumpOnceAsync(Request(), token);
                    repaired.Should().Be(b.Outbox.Marks.Count(m => m.Applied));
                    if (schedule == Schedule.AckBeforeApply)
                    {
                        b.Outbox.Claims.Should().ContainSingle(c => c.OutboxRecordId == target && c.DispatchAttempt == 2);
                        b.Outbox.Marks.Should().ContainSingle(m => m.Id == target && m.Attempt == 2 && m.Applied);
                        a.Outbox.Marks.Should().NotContain(m => m.Id == target);
                    }
                    else
                    {
                        b.Outbox.Claims.Should().NotContain(c => c.OutboxRecordId == target);
                        a.Outbox.Marks.Should().ContainSingle(m => m.Id == target && m.Attempt == 1 && m.Applied);
                    }
                }
                (await seed.Fixture.OutboxStore.MarkAsync(target, 1, OutboxRecordState.Dispatched, token)).Should().BeFalse();
                (await History()).Select(e => e.EventId).Should().Equal(committed.Select(e => e.EventId));
                calls.Should().ContainSingle().Which.Actor.Should().Be("A");
            }
            var final = await History();
            final.OfType<WorkflowCompletedEvent>().Should().ContainSingle();
            final.OfType<WorkflowStepCompletedEvent>().Should().ContainSingle();
            (await seed.Fixture.OutboxStore.GetStateAsync(target, token)).Value.Should().Be(OutboxRecordState.Dispatched);
            var drain = New("drain");
            _ = await drain.Pump.PumpOnceAsync(Request(), token);
            (await History()).Select(e => e.EventId).Should().Equal(final.Select(e => e.EventId));
        }
        finally
        {
            release.TrySetResult();
            if (original is not null) { try { await original; } catch (Exception) { } }
            foreach (var actor in actors) actor.Dispose();
        }
    }
}
