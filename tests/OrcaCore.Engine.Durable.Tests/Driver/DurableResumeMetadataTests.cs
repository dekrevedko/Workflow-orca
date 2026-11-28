using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Tests.Support;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableResumeMetadataTests
{
    private static readonly DateTimeOffset Original = new(2026, 11, 1, 10, 11, 12, TimeSpan.FromHours(2));
    private static readonly DateTimeOffset Matched = new(2026, 11, 2, 20, 0, 0, TimeSpan.Zero);
    private static readonly EventId InputId = EventId.Create("metadata-E");
    private static readonly EventId CauseId = EventId.Create("metadata-C");
    private static readonly CorrelationId Correlation = CorrelationId.Create("metadata-R");
    private static readonly WorkflowEventContract<Payload> Typed = WorkflowEventContract<Payload>.Create(EventName.Create("metadata-v7"), new EventContractVersion(7));
    private static readonly WorkflowEventContract Untyped = WorkflowEventContract.Create(Typed.EventName, Typed.Version);
    public static TheoryData<bool, bool, bool, bool> Matrix
    {
        get
        {
            var rows = new TheoryData<bool, bool, bool, bool>();
            foreach (var dynamic in new[] { false, true })
            foreach (var typed in new[] { false, true })
            foreach (var buffered in new[] { false, true })
            foreach (var cause in new[] { false, true }) rows.Add(dynamic, typed, buffered, cause);
            return rows;
        }
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    [Trait("AC", "AC-643")]
    public async Task OriginalMetadataAndExactPayloadBinding_SurviveMatchedTailAndZeroTailCheckpoint(bool dynamic, bool typed, bool buffered, bool cause)
    {
        var token = TestContext.Current.CancellationToken;
        using var store = new DurableTestStore();
        var recorder = new Recorder { Typed = typed };
        using var services = Services(recorder);
        var clock = new Clock(Matched);
        var runtime = Runtime(store, services, clock);
        var start = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State()).Then<Gate>();
        var definition = (dynamic ? start.Then<DynamicWait>() : start.Wait(typed ? Typed : Untyped, _ => Correlation))
            .Then<Capture>().Then<Following>().End().Build();
        runtime.RegisterDefinition(definition);
        var begun = await runtime.StartOrGetAsync<string, State>("metadata", definition.DefinitionId, definition.DefinitionVersion, "input", token);
        if (!buffered) await Until(() => Active(store, begun.InstanceId), runtime, begun.InstanceId);
        else (await Aggregate(store, begun.InstanceId)).WaitState.ActiveWaits.Should().BeEmpty("delivery must precede registration");
        var ingress = new DurableWorkflowEventIngressCore(runtime, store, store, driveAfterAcceptance: false);
        var accepted = await ingress.AcceptAsync(WorkflowInboundEvent<Payload>.Create(
            Typed, InputId, Correlation, cause ? CauseId : null, Original,
            new WorkflowEventRoute.Direct(begun.InstanceId), new Payload { Value = "independent" }), token);
        accepted.Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        if (!buffered)
        {
            var before = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
            (await store.LoadTailAsync(new WorkflowStreamId(begun.InstanceId), before.StreamVersion, token))
                .OfType<WorkflowWaitMatchedEvent>().Should().ContainSingle("active delivery is a matched tail, not a checkpoint");
        }
        await Until(async () => (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value.RuntimeState.PendingResumes.Count == 1, runtime, begun.InstanceId);
        recorder.Seen.Should().BeEmpty("one-command admission must checkpoint before business entry");
        var pending = (await store.LoadCheckpointAsync(begun.InstanceId, token)).Value;
        (await store.LoadTailAsync(new WorkflowStreamId(begun.InstanceId), pending.StreamVersion, token)).Should().BeEmpty("explicit materialized zero-tail cut");
        var matched = (await Events(store, begun.InstanceId)).OfType<WorkflowWaitMatchedEvent>().Single();
        matched.OccurredAt.Should().Be(Matched);
        matched.EventId.Should().NotBe(InputId);
        // New registry/runtime instances recover the exact materialized pending checkpoint.
        using var replacementServices = Services(recorder);
        var replacement = Runtime(store, replacementServices, new Clock(Matched.AddDays(3)));
        replacement.RegisterDefinition(definition);
        await Until(() => Task.FromResult(recorder.Following.Count == 1), replacement, begun.InstanceId);
        var envelope = recorder.Seen.Should().ContainSingle().Subject;
        envelope.EventId.Should().Be(InputId);
        envelope.CorrelationId.Should().Be(Correlation);
        envelope.EventContract.EventName.Should().Be(Typed.EventName);
        envelope.EventContract.Version.Should().Be(new EventContractVersion(7));
        envelope.OccurredAt.Should().Be(Original.ToUniversalTime());
        envelope.CausationEventId.Should().Be(cause ? CauseId : null);
        recorder.Following.Should().Equal(false);
        if (typed) recorder.Value.Should().Be("independent");
        recorder.WrongType.Should().BeOfType<ArgumentException>("a JSON-compatible nominally distinct type must reject before deserialization");
        (await Events(store, begun.InstanceId)).OfType<WorkflowResumeConsumedEvent>().Should().ContainSingle(e => e.WaitId == matched.WaitId);
        (await Aggregate(store, begun.InstanceId)).WaitState.PendingResumes.Should().BeEmpty();
    }

    private static ServiceProvider Services(Recorder recorder) => new ServiceCollection().AddSingleton(recorder)
        .AddTransient<Gate>().AddTransient<DynamicWait>().AddTransient<Capture>().AddTransient<Following>().BuildServiceProvider();
    private static DurableWorkflowRuntime Runtime(DurableTestStore store, IServiceProvider services, TimeProvider clock) =>
        new(new DurableCommandProcessor(store), new DurableDefinitionRegistry(services), clock,
            new DurableDriverBudget(1, TimeSpan.FromMinutes(1)), projectionStore: store);
    private static Task<DurableWorkflowAggregate> Aggregate(DurableTestStore store, InstanceId id) => new DurableAggregateLoader(store).LoadAsync(id, TestContext.Current.CancellationToken);
    private static async Task<bool> Active(DurableTestStore store, InstanceId id) => (await Aggregate(store, id)).WaitState.ActiveWaits.Count == 1;
    private static Task<IReadOnlyList<WorkflowEvent>> Events(DurableTestStore store, InstanceId id) => store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, TestContext.Current.CancellationToken);
    private static async Task Until(Func<Task<bool>> condition, DurableWorkflowRuntime runtime, InstanceId id)
    {
        for (var n = 0; n < 40 && !await condition(); n++)
        {
            await runtime.DriveAsync(id, TestContext.Current.CancellationToken);

        }
        (await condition()).Should().BeTrue("bounded committed transitions must reach the explicit boundary");
    }
    public sealed class State;
    public sealed class Payload { public string Value { get; set; } = ""; }
    public sealed class OtherPayload { public string Value { get; set; } = ""; }
    private sealed class Recorder
    {
        public bool Typed;
        public List<EventEnvelope> Seen { get; } = [];
        public List<bool> Following { get; } = [];
        public string? Value;
        public Exception? WrongType;
    }
    private sealed class Gate : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token) => ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
    private sealed class DynamicWait(Recorder recorder) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token) =>
            ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent(recorder.Typed ? Typed : Untyped, Correlation));
    }
    private sealed class Capture(Recorder recorder) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            if (context.ResumedEvent is { } envelope)
            {
                recorder.Seen.Add(envelope);
                if (recorder.Typed) recorder.Value = envelope.GetPayload(Typed).Value;
                try { _ = envelope.GetPayload(WorkflowEventContract<OtherPayload>.Create(Typed.EventName, Typed.Version)); }
                catch (Exception e) { recorder.WrongType = e; }
            }
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
    private sealed class Following(Recorder recorder) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            recorder.Following.Add(context.ResumedEvent is not null);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
}
