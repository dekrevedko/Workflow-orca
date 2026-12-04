using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;

namespace OrcaCore.Dag.ProcessProbe;

internal static class DagReadyCrashScenario
{
    private const string Ready = "dag-run-ready-v1";
    private const string ChildJoin = "dag-child-join-v1";

    internal static async Task RunAsync(string phase, string provider, string connection, string schema,
        string statePath, CancellationToken token)
    {
        var recovering = phase == "ready-recover";
        var holdMapper = phase == "ready-while-mapper";
        if (!recovering && phase is not ("ready-before-ack" or "ready-after-ack" or "ready-poisoned" or "ready-while-mapper"))
            throw new ArgumentOutOfRangeException(nameof(phase));
        var seed = recovering ? JsonSerializer.Deserialize<Seed>(await File.ReadAllTextAsync(statePath, token))! : null;
        var clock = new DiscoveryGateClock();
        var mappings = 0;
        var mapperEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var mapperGate = new ManualResetEventSlim();
        var child = Workflow.Durable<int>(DefinitionId.Parse("5db7b053-05d3-4d26-b405-e55526a27020"), DefinitionVersion.Initial)
            .Init<int>(value => value).End(value => value.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.Parse("d84e5ab8-4c71-42f1-a54f-96d14cc9c5e0"), DefinitionVersion.Initial);
        var node = graph.Node(DagNodeId.Create("only"), child.Reference).MapInput(input =>
        {
            Interlocked.Increment(ref mappings);
            if (holdMapper)
            {
                mapperEntered.TrySetResult();
                mapperGate.Wait(token);
            }
            return input.RunInput;
        });
        var plan = graph.Build();
        using var host = Host.CreateDefaultBuilder().ConfigureLogging(logging => logging.ClearProviders()).ConfigureServices(services =>
        {
            if (provider == "postgres") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
            else services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
            var descriptor = services.Single(item => item.ServiceType == typeof(IWorkflowOutboxStore));
            services.AddSingleton(sp => new ReadyOutbox((IWorkflowOutboxStore)descriptor.ImplementationFactory!(sp), phase));
            services.AddSingleton<IWorkflowOutboxStore>(sp => sp.GetRequiredService<ReadyOutbox>());
            if (!recovering) services.AddSingleton<TimeProvider>(clock);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("dag-ready-crash"), Pools = [] }
            }).AddWorkflow(child);
            services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 1 });
        }).Build();
        var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var events = host.Services.GetRequiredService<IWorkflowEventStore>();
        var outbox = host.Services.GetRequiredService<ReadyOutbox>();

        if (!recovering)
        {
            await host.StartAsync(token);
            // Startup discovery has completed on the empty schema; it cannot run again.
            await clock.Armed.Task.WaitAsync(token);
            var run = (await definition.StartOrGetAsync(17, StartIdempotencyKey.Create("ready-crash"), token)).GetHandleOrThrow();
            var notice = await outbox.Cut.Task.WaitAsync(token);
            notice.Kind.Should().Be(Ready);
            notice.DagRunOwner.Should().Be(run.RunId.Value);
            notice.RecipientHostId.Should().BeNull();
            notice.DagRunSubscriptionId.Should().BeNull();
            notice.DispatchAttempt.Should().Be(1);
            using var payload = JsonDocument.Parse(notice.Payload);
            var noticeVersion = payload.RootElement.GetProperty("version").GetInt64();
            payload.RootElement.GetProperty("runId").GetGuid().Should().Be(run.RunId.Value);
            payload.RootElement.GetProperty("subscriptionId").ValueKind.Should().Be(JsonValueKind.Null);
            var expected = phase switch
            {
                "ready-before-ack" => OutboxRecordState.Claimed,
                "ready-after-ack" or "ready-while-mapper" => OutboxRecordState.Dispatched,
                _ => OutboxRecordState.Poisoned
            };
            var dispatch = (await outbox.GetDispatchSnapshotAsync(notice.OutboxRecordId, token)).Value;
            dispatch.State.Should().Be(expected);
            dispatch.PoisonCode.Should().Be(expected == OutboxRecordState.Poisoned ? "DAG_READY_HINT_INVALID" : null);
            var tail = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId.Value), StreamVersion.Empty, token);
            tail.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.Created);
            tail.Should().NotContain(record => record.Kind == DagRunRecordKindV1.InputAdmitted);
            tail[^1].StreamVersion.Value.Should().Be(noticeVersion);
            var snapshot = await run.GetSnapshotAsync(token);
            snapshot.Nodes.Should().ContainSingle().Which.Status.Should().Be(DagNodeStatus.Ready);
            snapshot.Nodes[0].ChildInstanceId.Should().BeNull();
            if (holdMapper)
            {
                await mapperEntered.Task.WaitAsync(token);
                var expiredClaims = await outbox.ClaimAsync(new OutboxClaimRequest(
                    10, DateTimeOffset.UtcNow.AddHours(1), TimeSpan.FromSeconds(5))
                {
                    KindSelector = OutboxKindSelector.Including(Ready)
                }, token);
                expiredClaims.Should().BeEmpty("an acknowledged hint must not be claimed again while mapping stays blocked");
            }
            Volatile.Read(ref mappings).Should().Be(holdMapper ? 1 : 0);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new Seed(Environment.ProcessId,
                run.RunId, notice.OutboxRecordId, noticeVersion, dispatch)), token);
            Console.WriteLine($"DAG_RESTART_CUT phase={phase}");
            await Console.Out.FlushAsync(token);
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            return;
        }

        Environment.ProcessId.Should().NotBe(seed!.ProcessId);
        var reopened = await definition.GetRunAsync(seed.RunId, token);
        (await outbox.GetDispatchSnapshotAsync(seed.Notice, token)).Value.Should().Be(seed.Dispatch);
        var before = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(seed.RunId.Value), StreamVersion.Empty, token);
        before.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.Created);
        before[^1].StreamVersion.Value.Should().Be(seed.Version);
        before.Should().NotContain(record => record.Kind == DagRunRecordKindV1.InputAdmitted);
        var initial = await reopened.GetSnapshotAsync(token);
        initial.Nodes.Should().ContainSingle().Which.Status.Should().Be(DagNodeStatus.Ready);
        initial.Nodes[0].ChildInstanceId.Should().BeNull();
        await host.StartAsync(token);
        // Ready claims remain suppressed; completion of the real child-join pump
        // proves discovery and the durable child path made progress independently.
        await outbox.Joined.Task.WaitAsync(token);
        var terminal = await reopened.WaitForTerminalAsync(token);
        terminal.Status.Should().Be(DagRunStatus.Succeeded);
        (await reopened.GetOutputAsync(node, token)).Should().Be(new DagNodeOutputResult<int>.Available(17));
        Volatile.Read(ref mappings).Should().Be(1);
        var after = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(seed.RunId.Value), StreamVersion.Empty, token);
        var admission = after.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.InputAdmitted).Subject;
        admission.ChangedNodes.Should().ContainSingle().Which.Ordinal.Should().Be(0);
        var childId = terminal.Nodes[0].ChildInstanceId!;
        var childEvents = await events.LoadTailAsync(new WorkflowStreamId(childId), StreamVersion.Empty, token);
        childEvents.OfType<WorkflowStartedEvent>().Should().ContainSingle();
        var disposition = await outbox.GetDispatchSnapshotAsync(seed.Notice, token);
        disposition.HasValue.Should().BeTrue();
        disposition.Value.Should().Be(seed.Dispatch);
        await host.StopAsync(token);
    }

    private sealed record Seed(int ProcessId, DagRunId RunId, OutboxRecordId Notice, long Version,
        OutboxDispatchSnapshot Dispatch);

    private sealed class DiscoveryGateClock : TimeProvider
    {
        internal TaskCompletionSource Armed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow();
        public override long GetTimestamp() => TimeProvider.System.GetTimestamp();
        public override long TimestampFrequency => TimeProvider.System.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != TimeSpan.FromSeconds(4)) return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
            var timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Armed.TrySetResult();
            return timer;
        }
    }

    private sealed class ReadyOutbox(IWorkflowOutboxStore inner, string phase) : IWorkflowOutboxStore
    {
        private readonly ConcurrentDictionary<OutboxRecordId, OutboxWrite> writes = new();
        internal TaskCompletionSource<OutboxWrite> Cut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Joined { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken token) =>
            throw new InvalidOperationException("The shipped pumps must claim through their lane.");
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            if (phase == "ready-recover" && request.KindSelector?.Include?.Contains(Ready) == true) return [];
            var claimed = await inner.ClaimAsync(request, token);
            foreach (var write in claimed.Where(write => (write.Kind == Ready && write.RecipientHostId is null && write.DagRunSubscriptionId is null) || write.Kind == ChildJoin))
                writes[write.OutboxRecordId] = write;
            return phase == "ready-poisoned"
                ? claimed.Select(write => write.Kind == Ready && writes.ContainsKey(write.OutboxRecordId)
                    ? write with { Payload = "{}"u8.ToArray() }
                    : write).ToArray()
                : claimed;
        }
        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            if (state != OutboxRecordState.Dispatched || !writes.TryGetValue(id, out var write))
                return await inner.MarkAsync(id, attempt, state, token);
            if (write.Kind == Ready && phase == "ready-before-ack")
            {
                Cut.TrySetResult(write);
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            }
            var marked = await inner.MarkAsync(id, attempt, state, token);
            if (marked && write.Kind == Ready && phase is "ready-after-ack" or "ready-while-mapper")
            {
                Cut.TrySetResult(write);
                if (phase == "ready-after-ack")
                    await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            }
            if (marked && write.Kind == ChildJoin) Joined.TrySetResult();
            return marked;
        }
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) => inner.GetDispatchSnapshotAsync(id, token);
        public async Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token)
        {
            var marked = await inner.MarkPoisonedAsync(id, attempt, code, detail, token);
            if (marked && phase == "ready-poisoned" && writes.TryGetValue(id, out var write) && write.Kind == Ready)
                Cut.TrySetResult(write);
            return marked;
        }
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => inner.ReleaseAsync(id, attempt, token);
    }
}
