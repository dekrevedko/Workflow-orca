using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Recovery;

public sealed class DurableCreationTimeTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T1 = T0.AddHours(1);
    private static readonly DateTimeOffset T2 = T0.AddHours(2);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WinningProjectionWrite_RetainsOriginalCreationAcrossColdCheckpoint(bool legacy, bool suffix)
    {
        using var f = await Fixture.CreateAsync(legacy);
        if (suffix) await f.AppendStepAsync(T2);
        var origin = (WorkflowStartedEvent)(await f.Events.LoadTailAsync(new(f.Id), StreamVersion.Empty, Token))[0];
        var stale = (await f.Projections.GetAsync(f.Id, Token)).Value with { CreatedAt = T0.AddDays(4) };
        await f.Projections.ApplyAsync([new(f.Id, ProjectionOperationKind.UpsertSummary) { InstanceSnapshot = stale }], Token);
        var aggregate = await new DurableAggregateLoader(f.Events).LoadAsync(f.Id, Token);
        var requested = T0.AddHours(3);
        var decision = aggregate.DecideCancel(Cancel(f.Id, requested));
        var result = await f.Events.AppendAsync(new DurableCommitMaterializer().CreateBatch(
            f.Id, aggregate.StreamVersion, decision, aggregate, null), Token);
        result.IsSuccess.Should().BeTrue();
        var actual = (await f.Projections.GetAsync(f.Id, Token)).Value;
        actual.CreatedAt.Should().Be(origin.OccurredAt, "[Origin] only the original committed start creates the instance");
        actual.UpdatedAt.Should().Be(requested);
        actual.LastActiveAt.Should().Be(requested);
        actual.StreamVersion.Should().Be(suffix ? 4 : 3);
        actual.Status.Should().Be(WorkflowInstanceStatus.CancellationRequested);
        actual.DefinitionId.Should().Be(origin.DefinitionId);
        actual.DefinitionVersion.Should().Be(origin.DefinitionVersion);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Recovery_UsesCheckpointPairOrCapturedPrefixWithoutReadSideWrites(bool legacy, bool suffix)
    {
        using var f = await Fixture.CreateAsync(legacy);
        if (suffix) await f.AppendStepAsync(T2);
        var before = JsonSerializer.Serialize((await f.Projections.GetAsync(f.Id, Token)).Value, Json);
        var checkpoint = JsonSerializer.Serialize((await f.Events.LoadCheckpointAsync(f.Id, Token)).Value, Json);
        var spy = new PortSpy(f.Events);
        var aggregate = await new DurableAggregateLoader(spy).LoadExecutionStateAsync(f.Id, Token);
        aggregate.Aggregate.CreatedAt.Should().Be(T0);
        aggregate.Aggregate.UpdatedAt.Should().Be(suffix ? T2 : T1);
        aggregate.Aggregate.StreamVersion.Value.Should().Be(suffix ? 3 : 2);
        spy.CheckpointReads.Should().Be(1);
        spy.TailReads.Should().Equal(legacy ? [2L, 0L] : [2L]);
        spy.Appends.Should().Be(0);
        JsonSerializer.Serialize((await f.Projections.GetAsync(f.Id, Token)).Value, Json).Should().Be(before);
        JsonSerializer.Serialize((await f.Events.LoadCheckpointAsync(f.Id, Token)).Value, Json).Should().Be(checkpoint);
    }

    [Theory]
    [InlineData("omitted")]
    [InlineData("null")]
    [InlineData("created-correct")]
    [InlineData("created-wrong")]
    [InlineData("updated-correct")]
    [InlineData("updated-wrong")]
    public async Task LegacyPartialPair_IsReconstructedTogetherFromTheJournal(string shape)
    {
        using var f = await Fixture.CreateAsync(true);
        var state = State(f.Checkpoint.RuntimeState, shape);
        await f.ReplaceCheckpointAsync(f.Checkpoint with { RuntimeState = state });
        var spy = new PortSpy(f.Events);
        var aggregate = await new DurableAggregateLoader(spy).LoadAsync(f.Id, Token);
        aggregate.CreatedAt.Should().Be(T0);
        aggregate.UpdatedAt.Should().Be(T1, "[Pair] partial hints cannot replace either authoritative event-order date");
        spy.TailReads.Should().Equal(2L, 0L);
        spy.Appends.Should().Be(0);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("missing")]
    [InlineData("non-first")]
    [InlineData("duplicate")]
    [InlineData("wrong-instance")]
    [InlineData("missing-instance")]
    [InlineData("foreign-later")]
    [InlineData("null-later")]
    [InlineData("wrong-definition")]
    [InlineData("wrong-version")]
    public async Task InvalidLegacyOrigin_FailsBeforeACommandCanAppend(string fault)
    {
        using var f = await Fixture.CreateAsync(true);
        var spy = new PortSpy(f.Events)
        {
            RewriteTail = (after, rows) => after != 0 ? rows : fault switch
            {
                "short" => rows.Take(1).ToArray(),
                "missing" => [rows[1], rows[1]],
                "non-first" => [rows[1], rows[0]],
                "duplicate" => [rows[0], rows[0]],
                "wrong-instance" => [((WorkflowStartedEvent)rows[0]) with { InstanceId = NewId() }, rows[1]],
                "missing-instance" => [((WorkflowStartedEvent)rows[0]) with { InstanceId = null! }, rows[1]],
                "foreign-later" => [rows[0], ((WorkflowStepCompletedEvent)rows[1]) with { InstanceId = NewId() }],
                "null-later" => [rows[0], null!],
                "wrong-definition" => [((WorkflowStartedEvent)rows[0]) with { DefinitionId = DefinitionId.New() }, rows[1]],
                "wrong-version" => [((WorkflowStartedEvent)rows[0]) with { DefinitionVersion = new(2) }, rows[1]],
                _ => throw new InvalidOperationException()
            }
        };
        var before = JsonSerializer.Serialize((await f.Projections.GetAsync(f.Id, Token)).Value, Json);
        await Assert.ThrowsAsync<InvalidDataException>(() => new DurableCommandProcessor(spy).ProcessAsync(Cancel(f.Id, T2), Token));
        spy.Appends.Should().Be(0);
        JsonSerializer.Serialize((await f.Projections.GetAsync(f.Id, Token)).Value, Json).Should().Be(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginReadFailure_IsVisibleAndANewLoadCanRetry(bool cancellation)
    {
        using var f = await Fixture.CreateAsync(true);
        var spy = new PortSpy(f.Events)
        {
            BeforeTail = after => after != 0 ? Task.CompletedTask : cancellation
                ? Task.FromException(new OperationCanceledException(new CancellationToken(true)))
                : Task.FromException(new IOException("origin unavailable"))
        };
        var processor = new DurableCommandProcessor(spy);
        if (cancellation) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessAsync(Cancel(f.Id, T2), Token));
        else await Assert.ThrowsAsync<IOException>(() => processor.ProcessAsync(Cancel(f.Id, T2), Token));
        spy.Appends.Should().Be(0);
        spy.BeforeTail = null;
        (await new DurableAggregateLoader(spy).LoadAsync(f.Id, Token)).CreatedAt.Should().Be(T0);
    }

    [Fact]
    public async Task LaterHistory_DoesNotChangeTheCapturedPositionAndStaleCasCannotRewriteSummary()
    {
        using var f = await Fixture.CreateAsync(true);
        var advanced = false;
        var spy = new PortSpy(f.Events)
        {
            BeforeTail = async after =>
            {
                if (after == 0 && !advanced) { advanced = true; await f.AppendStepAsync(T0.AddHours(9)); }
            }
        };
        var aggregate = await new DurableAggregateLoader(spy).LoadAsync(f.Id, Token);
        advanced.Should().BeTrue();
        aggregate.StreamVersion.Value.Should().Be(2, "[CapturedW] the independent origin lookup does not adopt the later head");
        aggregate.CreatedAt.Should().Be(T0);
        aggregate.UpdatedAt.Should().Be(T1);
        var before = JsonSerializer.Serialize((await f.Projections.GetAsync(f.Id, Token)).Value, Json);
        var decision = aggregate.DecideCancel(Cancel(f.Id, T2));
        var result = await f.Events.AppendAsync(new DurableCommitMaterializer().CreateBatch(f.Id,
            aggregate.StreamVersion, decision, aggregate, null), Token);
        result.IsSuccess.Should().BeFalse();
        result.Error.Should().BeOfType<WorkflowConcurrencyException>();
        JsonSerializer.Serialize((await f.Projections.GetAsync(f.Id, Token)).Value, Json).Should().Be(before);
        (await f.Events.LoadTailAsync(new(f.Id), StreamVersion.Empty, Token)).Should().HaveCount(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoCheckpoint_PreservesEmptyAndFullReplayBehavior(bool started)
    {
        using var f = await Fixture.CreateAsync(false, saveCheckpoint: false, started: started);
        var spy = new PortSpy(f.Events);
        var aggregate = await new DurableAggregateLoader(spy).LoadAsync(f.Id, Token);
        aggregate.CreatedAt.Should().Be(started ? T0 : null);
        aggregate.UpdatedAt.Should().Be(started ? T1 : null);
        spy.TailReads.Should().Equal(0L);
        spy.Appends.Should().Be(0);
    }

    [Theory]
    [InlineData("omitted")]
    [InlineData("created-correct")]
    [InlineData("complete")]
    public async Task ZeroCheckpoint_DoesNotInventAnEstablishedOrigin(string shape)
    {
        using var f = await Fixture.CreateAsync(false, saveCheckpoint: false, started: false);
        var checkpoint = new CheckpointWrite(f.Id, StreamVersion.Empty, "application/octet-stream", [1])
            { RuntimeState = State(new(), shape) };
        await f.ReplaceCheckpointAsync(checkpoint);
        var spy = new PortSpy(f.Events);
        if (shape == "omitted")
        {
            var loaded = await new DurableAggregateLoader(spy).LoadAsync(f.Id, Token);
            loaded.CreatedAt.Should().BeNull(); loaded.UpdatedAt.Should().BeNull();
            spy.TailReads.Should().Equal(0L);
        }
        else await Assert.ThrowsAsync<InvalidDataException>(() => new DurableAggregateLoader(spy).LoadAsync(f.Id, Token));
        spy.Appends.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackwardsRecordedClock_UsesFirstAndWthEventsRatherThanMinOrMax(bool legacy)
    {
        using var f = await Fixture.CreateAsync(legacy, updateAt: T0.AddHours(-1));
        var aggregate = await new DurableAggregateLoader(f.Events).LoadAsync(f.Id, Token);
        aggregate.CreatedAt.Should().Be(T0);
        aggregate.UpdatedAt.Should().Be(T0.AddHours(-1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyOrigin_ValidatesOnlyTheAvailableDefinitionComponents(bool omitId)
    {
        using var f = await Fixture.CreateAsync(true);
        await f.ReplaceCheckpointAsync(f.Checkpoint with
        {
            DefinitionId = omitId ? null : f.Checkpoint.DefinitionId,
            DefinitionVersion = omitId ? f.Checkpoint.DefinitionVersion : null
        });
        var aggregate = await new DurableAggregateLoader(f.Events).LoadAsync(f.Id, Token);
        aggregate.CreatedAt.Should().Be(T0); aggregate.UpdatedAt.Should().Be(T1);
    }

    [Fact]
    public async Task UnboundResourceCheckpoint_RetainsFirstFactSemanticsWithoutInventingAWorkflow()
    {
        using var f = await Fixture.CreateAsync(false, saveCheckpoint: false, started: false);
        var fact = new WorkflowResourcePoolAcquiredEvent
        {
            EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = f.Id,
            CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = T0,
            HolderKey = "unbound", Tickets = [new(Guid.NewGuid(), "cpu", 1, f.Id, "unbound", T0, null)]
        };
        (await f.Events.AppendAsync(new ProviderCommitBatch { StreamId = new(f.Id), ExpectedVersion = StreamVersion.Empty, Events = [fact] }, Token)).IsSuccess.Should().BeTrue();
        var materialized = DurableWorkflowAggregate.Rehydrate(f.Id, null, [fact]);
        await f.ReplaceCheckpointAsync(new(f.Id, new(1), "application/octet-stream", [1])
            { RuntimeState = State(materialized.ToCheckpointRuntimeState(), "omitted") });
        var aggregate = await new DurableAggregateLoader(f.Events).LoadAsync(f.Id, Token);
        aggregate.CreatedAt.Should().Be(T0); aggregate.UpdatedAt.Should().Be(T0);
        aggregate.DefinitionId.Should().BeNull(); aggregate.DefinitionVersion.Should().BeNull();
        aggregate.Snapshot.ActiveResourceTickets.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ForeignOrMissingCheckpointHeader_FailsBeforeAppend(bool legacy, bool missing)
    {
        using var f = await Fixture.CreateAsync(legacy);
        var spy = new PortSpy(f.Events)
        {
            RewriteCheckpoint = checkpoint => checkpoint with { InstanceId = missing ? null! : NewId() }
        };
        var before = JsonSerializer.Serialize((await f.Projections.GetAsync(f.Id, Token)).Value, Json);
        await Assert.ThrowsAsync<InvalidDataException>(() => new DurableCommandProcessor(spy).ProcessAsync(Cancel(f.Id, T2), Token));
        spy.Appends.Should().Be(0);
        JsonSerializer.Serialize((await f.Projections.GetAsync(f.Id, Token)).Value, Json).Should().Be(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinueAsNew_BothWritersRetainOriginAndUseTheNewFactTime(bool structured)
    {
        using var f = await Fixture.CreateAsync(false);
        var processor = new DurableCommandProcessor(f.Events);
        var result = await processor.ProcessAsync(new ContinueAsNewCommand
        {
            CommandId = CommandId.New(), InstanceId = f.Id, RequestedAt = T2,
            StateContentType = f.Checkpoint.ContentType, StatePayload = [2],
            Envelope = structured ? new() { ContentType = f.Checkpoint.ContentType, Payload = [2] } : null,
            ExpectedStreamVersion = f.Checkpoint.StreamVersion
        }, Token);
        result.Outcome.Should().Be(DurableCommandOutcome.Committed);
        var checkpoint = (await f.Events.LoadCheckpointAsync(f.Id, Token)).Value;
        checkpoint.RuntimeState.CreatedAt.Should().Be(T0);
        checkpoint.RuntimeState.UpdatedAt.Should().Be(T2, "[Rollover] capture after projecting the continued fact");
        checkpoint.ContinueAsNewGeneration.Should().Be(1);
        var loaded = await new DurableAggregateLoader(f.Events).LoadAsync(f.Id, Token);
        loaded.CreatedAt.Should().Be(T0); loaded.UpdatedAt.Should().Be(T2);
        var raw = (await f.Projections.GetAsync(f.Id, Token)).Value;
        raw.CreatedAt.Should().Be(T0); raw.UpdatedAt.Should().Be(T2);
        var tail = await f.Events.LoadTailAsync(new(f.Id), StreamVersion.Empty, Token);
        tail.OfType<WorkflowStartedEvent>().Should().ContainSingle();
        tail.OfType<WorkflowContinuedAsNewEvent>().Should().ContainSingle().Which.OccurredAt.Should().Be(T2);
    }

    [Fact]
    public void AbsentMetadata_RetainsLegacyWireShapeAndPresentDatesKeepExactTicksAndOffsets()
    {
        var absent = JsonSerializer.SerializeToNode(new WorkflowRuntimeCheckpointState(), Json)!.AsObject();
        absent.ContainsKey("createdAt").Should().BeFalse(); absent.ContainsKey("updatedAt").Should().BeFalse();
        var created = T0.ToOffset(TimeSpan.FromMinutes(345)).AddTicks(1234567);
        var updated = T1.ToOffset(TimeSpan.FromMinutes(-210)).AddTicks(7654321);
        var state = new WorkflowRuntimeCheckpointState { CreatedAt = created, UpdatedAt = updated };
        var roundTrip = JsonSerializer.Deserialize<WorkflowRuntimeCheckpointState>(JsonSerializer.Serialize(state, Json), Json)!;
        roundTrip.CreatedAt!.Value.EqualsExact(created).Should().BeTrue();
        roundTrip.UpdatedAt!.Value.EqualsExact(updated).Should().BeTrue();
    }

    private static CancelWorkflowCommand Cancel(InstanceId id, DateTimeOffset time) =>
        new() { CommandId = CommandId.New(), InstanceId = id, RequestedAt = time };
    private static InstanceId NewId() => InstanceId.Parse(Guid.NewGuid().ToString());

    private static WorkflowRuntimeCheckpointState State(WorkflowRuntimeCheckpointState state, string shape)
    {
        var node = JsonSerializer.SerializeToNode(state, Json)!.AsObject();
        node.Remove("createdAt"); node.Remove("updatedAt");
        if (shape == "null") { node["createdAt"] = null; node["updatedAt"] = null; }
        if (shape.StartsWith("created", StringComparison.Ordinal) || shape == "complete")
            node["createdAt"] = JsonValue.Create(shape == "created-wrong" ? T0.AddDays(5) : T0);
        if (shape.StartsWith("updated", StringComparison.Ordinal) || shape == "complete")
            node["updatedAt"] = JsonValue.Create(shape == "updated-wrong" ? T1.AddDays(5) : T1);
        return node.Deserialize<WorkflowRuntimeCheckpointState>(Json)!;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        internal InstanceId Id { get; } = NewId();
        internal DefinitionId Definition { get; } = DefinitionId.New();
        internal IWorkflowEventStore Events => services.GetRequiredService<IWorkflowEventStore>();
        internal IWorkflowProjectionStore Projections => services.GetRequiredService<IWorkflowProjectionStore>();
        internal CheckpointWrite Checkpoint { get; private set; } = null!;
        private readonly List<WorkflowEvent> facts = [];

        internal static async Task<Fixture> CreateAsync(bool legacy, bool saveCheckpoint = true, bool started = true, DateTimeOffset? updateAt = null)
        {
            var f = new Fixture();
            try
            {
                if (!started) return f;
                var aggregate = DurableWorkflowAggregate.Empty(f.Id);
                var decision = aggregate.DecideStart(new StartWorkflowCommand
                {
                    CommandId = CommandId.New(), InstanceId = f.Id, RequestedAt = T0,
                    DefinitionId = f.Definition, DefinitionVersion = DefinitionVersion.Initial
                });
                (await f.Events.AppendAsync(new DurableCommitMaterializer().CreateBatch(f.Id, StreamVersion.Empty, decision, aggregate, null), Token)).IsSuccess.Should().BeTrue();
                f.facts.AddRange(decision.Events);
                await f.AppendStepAsync(updateAt ?? T1);
                if (saveCheckpoint)
                {
                    aggregate = DurableWorkflowAggregate.Rehydrate(f.Id, null, f.facts);
                    f.Checkpoint = new(f.Id, aggregate.StreamVersion, "application/octet-stream", [1])
                    {
                        DefinitionId = f.Definition, DefinitionVersion = DefinitionVersion.Initial,
                        RootInstanceId = f.Id, Status = WorkflowInstanceStatus.Running,
                        RuntimeState = legacy ? State(aggregate.ToCheckpointRuntimeState(), "omitted") : aggregate.ToCheckpointRuntimeState()
                    };
                    await f.ReplaceCheckpointAsync(f.Checkpoint);
                }
                return f;
            }
            catch { f.Dispose(); throw; }
        }

        internal async Task AppendStepAsync(DateTimeOffset at)
        {
            var aggregate = DurableWorkflowAggregate.Rehydrate(Id, null, facts);
            var fact = new WorkflowStepCompletedEvent
            {
                EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = Id,
                CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = at,
                StepPath = "root/" + facts.Count
            };
            (await Events.AppendAsync(new DurableCommitMaterializer().CreateBatch(Id, aggregate.StreamVersion, new([fact]), aggregate, null), Token)).IsSuccess.Should().BeTrue();
            facts.Add(fact);
        }

        internal async Task ReplaceCheckpointAsync(CheckpointWrite checkpoint) =>
            (await Events.AppendAsync(new ProviderCommitBatch { StreamId = new(Id), ExpectedVersion = checkpoint.StreamVersion, Checkpoint = checkpoint }, Token)).IsSuccess.Should().BeTrue();
        public void Dispose() => services.Dispose();
    }

    private sealed class PortSpy(IWorkflowEventStore inner) : IWorkflowEventStore
    {
        public Task<Option<DagRunCheckpointV1>> LoadDagRunCheckpointAsync(WorkflowStreamId id, CancellationToken token) => inner.LoadDagRunCheckpointAsync(id, token);
        public Task<Option<DagRunDiscoveryV1>> GetDagRunByStartKeyAsync(DagRunStartKeyV1 key, CancellationToken token) => inner.GetDagRunByStartKeyAsync(key, token);
        public Task<IReadOnlyList<DagRunRecordV1>> LoadDagRunTailAsync(WorkflowStreamId id, StreamVersion after, CancellationToken token) => inner.LoadDagRunTailAsync(id, after, token);
        public Task<DagRunLeaseResultV1> AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token) => inner.AcquireDagRunLeaseAsync(request, token);
        public Task<DagRunLeaseResultV1> RenewDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token) => inner.RenewDagRunLeaseAsync(request, token);
        public Task<DagRunLeaseResultV1> ReleaseDagRunLeaseAsync(DagRunFenceV1 fence, CancellationToken token) => inner.ReleaseDagRunLeaseAsync(fence, token);
        public Task CancelDagRunLeaseRequestAsync(Guid run, Guid owner, Guid request, CancellationToken token) => inner.CancelDagRunLeaseRequestAsync(run, owner, request, token);
        public Task<IReadOnlyList<DagRunDiscoveryV1>> ListRecoverableDagRunsAsync(DagRunDiscoveryRequestV1 request, CancellationToken token) => inner.ListRecoverableDagRunsAsync(request, token);
        public Task<DagRunSubscribeResultV1> SubscribeDagRunAsync(DagRunSubscriptionV1 subscription, CancellationToken token) => inner.SubscribeDagRunAsync(subscription, token);
        public Task UnsubscribeDagRunAsync(Guid subscription, Guid recipient, CancellationToken token) => inner.UnsubscribeDagRunAsync(subscription, recipient, token);
        public Task<int> PruneExpiredDagRunObserversAsync(int max, CancellationToken token) => inner.PruneExpiredDagRunObserversAsync(max, token);
        internal int CheckpointReads { get; private set; }
        internal int Appends { get; private set; }
        internal List<long> TailReads { get; } = [];
        internal Func<long, Task>? BeforeTail { get; set; }
        internal Func<long, IReadOnlyList<WorkflowEvent>, IReadOnlyList<WorkflowEvent>>? RewriteTail { get; init; }
        internal Func<CheckpointWrite, CheckpointWrite>? RewriteCheckpoint { get; init; }
        public async Task<Option<CheckpointWrite>> LoadCheckpointAsync(InstanceId id, CancellationToken token)
        {
            CheckpointReads++;
            var checkpoint = await inner.LoadCheckpointAsync(id, token);
            return checkpoint.HasValue && RewriteCheckpoint is { } rewrite ? Option<CheckpointWrite>.Some(rewrite(checkpoint.Value)) : checkpoint;
        }
        public Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        { Appends++; return inner.AppendAsync(batch, token); }
        public async Task<IReadOnlyList<WorkflowEvent>> LoadTailAsync(WorkflowStreamId id, StreamVersion after, CancellationToken token)
        {
            TailReads.Add(after.Value);
            if (BeforeTail is { } before) await before(after.Value);
            var rows = await inner.LoadTailAsync(id, after, token);
            return RewriteTail?.Invoke(after.Value, rows) ?? rows;
        }
    }
}
