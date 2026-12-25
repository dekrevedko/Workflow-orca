using System.Reflection;
using AwesomeAssertions;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Facade;

public sealed class DurableStartTimestampTests
{
    [Fact]
    public async Task StartAndReplayReconcileOnlyTheirOwnLeaseCheckpoints()
    {
        using var f = await SeedAsync();
        var replay = await f.Definition.StartOrGetAsync(40, StartIdempotencyKey.Create("start-origin"),
            TestContext.Current.CancellationToken);
        replay.GetHandleOrThrow().InstanceId.Should().Be(f.Instance.InstanceId);
        f.Probe.LeaseScans.Should().Be(0);
        f.Probe.CheckpointOwners.Should().NotBeEmpty().And.OnlyContain(id => id.Equals(f.Instance.InstanceId));
    }

    [Fact]
    public async Task SnapshotStart_UsesCommittedOriginAcrossStaleProjectionReplayAndReopen()
    {
        using var f = await SeedAsync(); var token = TestContext.Current.CancellationToken;
        var projected = (await f.Store.GetAsync(f.Instance.InstanceId, token)).Value;
        var stale = projected with { CreatedAt = f.Start.OccurredAt.AddHours(1) };
        await f.Store.ApplyAsync([new(f.Instance.InstanceId, ProjectionOperationKind.UpsertSummary) { InstanceSnapshot = stale }], token);
        var first = await f.Instance.GetSnapshotAsync(token);
        first.StartedAt.Should().Be(f.Start.OccurredAt, "the committed stream origin is independent of the stale summary");
        f.Probe.TailReads.Should().Be(1);
        (await f.Instance.GetSnapshotAsync(token)).StartedAt.Should().Be(f.Start.OccurredAt);
        f.Probe.TailReads.Should().Be(1, "successful origin is cached on this handle");
        var replay = await f.Definition.StartOrGetAsync(40, StartIdempotencyKey.Create("start-origin"), token);
        replay.Should().BeOfType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>().Which.WasExisting.Should().BeTrue();
        (await replay.GetHandleOrThrow().GetSnapshotAsync(token)).StartedAt.Should().Be(f.Start.OccurredAt);
        var reopened = await f.Definition.GetInstanceAsync(f.Instance.InstanceId, token);
        f.Probe.TailReads.Should().Be(2, "reopen itself must not load the history");
        (await reopened.GetSnapshotAsync(token)).StartedAt.Should().Be(f.Start.OccurredAt);
        var completedAt = f.Start.OccurredAt.AddHours(2);
        await f.Store.ApplyAsync([new(f.Instance.InstanceId, ProjectionOperationKind.UpsertSummary)
            { InstanceSnapshot = stale with { Status = WorkflowInstanceStatus.Completed, UpdatedAt = completedAt } }], token);
        var finalHandle = await f.Definition.GetInstanceAsync(f.Instance.InstanceId, token);
        var final = await finalHandle.GetSnapshotAsync(token);
        final.StartedAt.Should().Be(f.Start.OccurredAt);
        final.CompletedAt.Should().Be(completedAt, "terminal time still comes from the terminal projection");
        f.Probe.HideProjection = true;
        await Assert.ThrowsAsync<WorkflowInstanceNotFoundException>(async () => await reopened.GetSnapshotAsync(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotStart_FailedOrCancelledFirstReadCanRetry(bool cancellation)
    {
        using var f = await SeedAsync(); var token = TestContext.Current.CancellationToken;
        f.Probe.NextTailError = cancellation ? new OperationCanceledException(new CancellationToken(true)) : new IOException("origin read failed");
        if (cancellation) await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await f.Instance.GetSnapshotAsync(token));
        else await Assert.ThrowsAsync<IOException>(async () => await f.Instance.GetSnapshotAsync(token));
        (await f.Instance.GetSnapshotAsync(token)).StartedAt.Should().Be(f.Start.OccurredAt);
        (await f.Instance.GetSnapshotAsync(token)).StartedAt.Should().Be(f.Start.OccurredAt);
        f.Probe.TailReads.Should().Be(2, "only a validated successful timestamp is memoized");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-instance")]
    [InlineData("wrong-definition")]
    [InlineData("wrong-version")]
    [InlineData("duplicate")]
    public async Task SnapshotStart_RejectsMissingOrAmbiguousBoundOrigin(string fault)
    {
        using var f = await SeedAsync(); var token = TestContext.Current.CancellationToken;
        f.Probe.RewriteTail = rows => fault switch
        {
            "missing" => rows.Skip(1).ToArray(),
            "wrong-instance" => [f.Start with { InstanceId = InstanceId.Parse(Guid.NewGuid().ToString()) }, .. rows.Skip(1)],
            "wrong-definition" => [f.Start with { DefinitionId = DefinitionId.New() }, .. rows.Skip(1)],
            "wrong-version" => [f.Start with { DefinitionVersion = new DefinitionVersion(2) }, .. rows.Skip(1)],
            "duplicate" => [.. rows, f.Start],
            _ => throw new InvalidOperationException()
        };
        await Assert.ThrowsAsync<InvalidDataException>(async () => await f.Instance.GetSnapshotAsync(token));
        f.Probe.RewriteTail = null;
        (await f.Instance.GetSnapshotAsync(token)).StartedAt.Should().Be(f.Start.OccurredAt);
    }

    [Fact]
    public async Task SnapshotStart_LegacyStartWithoutFingerprintRemainsReadable()
    {
        using var f = await SeedAsync();
        f.Probe.RewriteTail = rows => [f.Start with { DefinitionFingerprint = null }, .. rows.Skip(1)];
        (await f.Instance.GetSnapshotAsync(TestContext.Current.CancellationToken)).StartedAt.Should().Be(f.Start.OccurredAt);
    }

    [Fact]
    [Trait("AC", "AC-700")]
    public async Task CancelledOriginReadCannotStartFailureCheckpointRead()
    {
        using var f = await SeedAsync();
        var token = TestContext.Current.CancellationToken;
        var id = f.Instance.InstanceId;
        var projection = (await f.Store.GetAsync(id, token)).Value;
        Assert.NotNull(projection.StreamVersion);
        await f.Store.ApplyAsync([new(id, ProjectionOperationKind.UpsertSummary)
        {
            InstanceSnapshot = projection with { Status = WorkflowInstanceStatus.Failed, ActiveWaits = [] }
        }], token);
        f.Probe.CheckpointOwners.Clear();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Probe.HoldTail = () => { entered.SetResult(); return release.Task; };
        var waiting = f.Instance.WaitForTerminalAsync(caller.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await caller.CancelAsync();
        }
        finally { release.TrySetResult(); }
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            waiting.WaitAsync(TimeSpan.FromSeconds(5), token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Empty(f.Probe.CheckpointOwners);
    }

    private static async Task<Fixture> SeedAsync()
    {
        var store = new InMemoryWorkflowProvider();
        var ports = DispatchProxy.Create<DurableWorkflowFacadeTests.AllProviderPorts, OriginProbe>();
        var probe = (OriginProbe)(object)ports; probe.Store = store;
        var notifications = new DurableFacadeNotificationHub();
        var processor = new DurableCommandProcessor(ports, runtimeObserver: notifications);
        var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(), TimeProvider.System, projectionStore: ports);
        var registry = new DurableWorkflowDefinitionRegistry(runtime, ports, ports, processor, notifications, TimeProvider.System);
        var definition = registry.Register(Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value)
            .Wait(WorkflowEventContract.Create(EventName.Create("held-origin"), EventContractVersion.Initial), _ => CorrelationId.Create("origin"))
            .End(state => state.Value).Build()).GetHandleOrThrow();
        var instance = (await definition.StartOrGetAsync(40, StartIdempotencyKey.Create("start-origin"), TestContext.Current.CancellationToken)).GetHandleOrThrow();
        var rows = await store.LoadTailAsync(new(instance.InstanceId), StreamVersion.Empty, TestContext.Current.CancellationToken);
        var start = rows.First().Should().BeOfType<WorkflowStartedEvent>().Subject;
        probe.TailReads = 0;
        return new(store, probe, definition, instance, start, notifications);
    }

    private sealed record Fixture(InMemoryWorkflowProvider Store, OriginProbe Probe, DurableDefinitionHandle<int, int> Definition,
        WorkflowInstanceHandle<int> Instance, WorkflowStartedEvent Start, DurableFacadeNotificationHub Notifications) : IDisposable
    {
        public void Dispose() => Notifications.Dispose();
    }

    public class OriginProbe : DispatchProxy
    {
        internal InMemoryWorkflowProvider Store { get; set; } = null!;
        internal int TailReads { get; set; }
        internal Func<Task>? HoldTail { get; set; }
        internal int LeaseScans { get; private set; }
        internal List<InstanceId> CheckpointOwners { get; } = [];
        internal Exception? NextTailError { get; set; }
        internal bool HideProjection { get; set; }
        internal Func<IReadOnlyList<WorkflowEvent>, IReadOnlyList<WorkflowEvent>>? RewriteTail { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IWorkflowProjectionStore.GetAsync) && args![0] is InstanceId && HideProjection)
                return Task.FromResult(Option<WorkflowProjectionSnapshot>.None);
            if (method.Name == nameof(IWorkflowProjectionStore.ListLeaseRecoveryCandidatesAsync)) LeaseScans++;
            if (method.Name == nameof(IWorkflowEventStore.LoadCheckpointAsync)) CheckpointOwners.Add((InstanceId)args![0]!);
            if (method.Name == nameof(IWorkflowEventStore.LoadTailAsync))
            {
                TailReads++;
                if (NextTailError is { } error) { NextTailError = null; return Task.FromException<IReadOnlyList<WorkflowEvent>>(error); }
                return ReadAsync((Task<IReadOnlyList<WorkflowEvent>>)method.Invoke(Store, args)!);
            }
            return method.Invoke(Store, args);
        }
        private async Task<IReadOnlyList<WorkflowEvent>> ReadAsync(Task<IReadOnlyList<WorkflowEvent>> read)
        {
            var rows = await read;
            if (HoldTail is not null) await HoldTail();
            return RewriteTail?.Invoke(rows) ?? rows;
        }
    }
}
