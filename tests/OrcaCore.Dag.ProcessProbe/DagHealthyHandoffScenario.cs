using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.TestSupport;

namespace OrcaCore.Dag.ProcessProbe;

internal static class DagHealthyHandoffScenario
{
    private const string StartKind = "dag-child-start-v1";
    private const string JoinKind = "dag-child-join-v1";

    internal static async Task RunAsync(string phase, string provider, string connection, string schema,
        string statePath, CancellationToken token)
    {
        var recovering = phase == "handoff-healthy-recover";
        var seed = recovering ? JsonSerializer.Deserialize<Seed>(await File.ReadAllTextAsync(statePath, token))! : null;
        var cut = seed?.Cut ?? phase;
        var child = Workflow.Durable<int>(DefinitionId.Parse("9e02f288-b843-457b-8254-33cf77c48770"), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value * 2).Build();
        var maps = 0;
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.Parse("1d06e974-c56e-4729-8e8a-fd9a90cb985a"), DefinitionVersion.Initial);
        var node = graph.Node(DagNodeId.Create("only"), child.Reference).MapInput(input =>
        {
            Interlocked.Increment(ref maps);
            return input.RunInput + 1;
        });
        var plan = graph.Build();
        var cutBatch = new TaskCompletionSource<ProviderCommitBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task HookAsync(ProviderCommitBatch batch, bool after, CancellationToken ct)
        {
            if (recovering) return;
            var kind = cut is "handoff-before-intent" or "handoff-after-intent"
                ? DagRunRecordKindV1.InputAdmitted : DagRunRecordKindV1.ChildJoined;
            var expectedAfter = cut is "handoff-after-intent" or "handoff-after-join";
            if (cut == "handoff-after-join-ack" || after != expectedAfter ||
                batch.DagRun?.Records.Any(record => record.Kind == kind && record.ChangedNodes.Any(change => change.Ordinal == 0)) != true)
                return;
            if (cutBatch.TrySetResult(batch)) await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(ct);
        }
        using var host = Host.CreateDefaultBuilder().ConfigureLogging(logging => logging.ClearProviders()).ConfigureServices(services =>
        {
            if (provider == "postgres") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
            else services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
            var eventPort = services.Single(item => item.ServiceType == typeof(IWorkflowEventStore));
            services.AddSingleton(sp => new DagDiamondEventProbe(
                (IWorkflowEventStore)eventPort.ImplementationFactory!(sp), sp.GetRequiredService<IWorkflowInboxStore>())
            {
                BeforeCommitAsync = (batch, ct) => HookAsync(batch, false, ct),
                AfterCommitAsync = (batch, ct) => HookAsync(batch, true, ct)
            });
            services.AddSingleton<IWorkflowEventStore>(sp => sp.GetRequiredService<DagDiamondEventProbe>());
            var outboxPort = services.Single(item => item.ServiceType == typeof(IWorkflowOutboxStore));
            services.AddSingleton(sp => new HandoffOutbox((IWorkflowOutboxStore)outboxPort.ImplementationFactory!(sp), cut, recovering, seed?.JoinNotice));
            services.AddSingleton<IWorkflowOutboxStore>(sp => sp.GetRequiredService<HandoffOutbox>());
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("dag-healthy-handoff"), Pools = [] }
            }).AddWorkflow(child);
            services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 1 });
        }).Build();
        var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var events = host.Services.GetRequiredService<DagDiamondEventProbe>().Inner;
        var outbox = host.Services.GetRequiredService<HandoffOutbox>();

        if (!recovering)
        {
            await host.StartAsync(token);
            var run = (await definition.StartOrGetAsync(20, StartIdempotencyKey.Create("healthy-handoff"), token)).GetHandleOrThrow();
            ProviderCommitBatch? heldBatch = null;
            if (cut != "handoff-after-join-ack") heldBatch = await cutBatch.Task.WaitAsync(token);
            else await outbox.AfterJoinAck.Task.WaitAsync(token);
            var childId = ChildId(run.RunId);
            var tail = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId.Value), StreamVersion.Empty, token);
            var childTail = await events.LoadTailAsync(new WorkflowStreamId(childId), StreamVersion.Empty, token);
            var beforeIntent = cut == "handoff-before-intent";
            var afterIntent = cut == "handoff-after-intent";
            var afterJoin = cut is "handoff-after-join" or "handoff-after-join-ack";
            OutboxRecordId startId;
            OutboxRecordId? joinId = null;
            int? joinAttempt = null;
            if (beforeIntent || afterIntent)
            {
                var proposed = heldBatch!.OutboxRecords.Should().ContainSingle(write => write.Kind == StartKind).Subject;
                startId = proposed.OutboxRecordId;
                var admission = heldBatch.DagRun!.Records.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.InputAdmitted).Subject;
                admission.ChangedNodes.Single().ChildInstanceId.Should().Be(childId);
                admission.ChangedNodes.Single().InputWrite!.Bytes.Should().Equal("21"u8.ToArray());
                var startState = await outbox.GetStateAsync(startId, token);
                startState.HasValue.Should().Be(!beforeIntent);
                if (afterIntent) startState.Value.Should().Be(OutboxRecordState.Pending);
                childTail.Should().BeEmpty();
            }
            else
            {
                var start = await outbox.StartClaim.Task.WaitAsync(token);
                startId = start.OutboxRecordId;
                (await outbox.GetStateAsync(startId, token)).Value.Should().Be(OutboxRecordState.Dispatched);
                var join = await outbox.JoinClaim.Task.WaitAsync(token);
                joinId = join.OutboxRecordId;
                joinAttempt = join.DispatchAttempt;
                joinAttempt.Should().Be(1);
                (await outbox.GetStateAsync(join.OutboxRecordId, token)).Value.Should().Be(cut == "handoff-after-join-ack"
                    ? OutboxRecordState.Dispatched : OutboxRecordState.Claimed);
                AssertChild(childTail, childId, run.RunId);
            }
            AssertCutTail(tail, beforeIntent, afterJoin, childId);
            var snapshot = await run.GetSnapshotAsync(token);
            snapshot.Status.Should().Be(afterJoin ? DagRunStatus.Succeeded : DagRunStatus.Running);
            snapshot.Nodes[0].ChildInstanceId.Should().Be(beforeIntent ? null : childId);
            Volatile.Read(ref maps).Should().Be(1);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new Seed(cut, Environment.ProcessId,
                run.RunId, childId, startId, joinId, joinAttempt, tail[^1].StreamVersion.Value)), token);
            Console.WriteLine($"DAG_RESTART_CUT phase={phase}");
            await Console.Out.FlushAsync(token);
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            return;
        }

        Environment.ProcessId.Should().NotBe(seed!.ProcessId);
        ChildId(seed.RunId).Should().Be(seed.ChildId);
        var before = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(seed.RunId.Value), StreamVersion.Empty, token);
        var preIntent = cut == "handoff-before-intent";
        var committedJoin = cut is "handoff-after-join" or "handoff-after-join-ack";
        AssertCutTail(before, preIntent, committedJoin, seed.ChildId);
        before[^1].StreamVersion.Value.Should().Be(seed.Version);
        var preChild = await events.LoadTailAsync(new WorkflowStreamId(seed.ChildId), StreamVersion.Empty, token);
        if (cut is "handoff-before-intent" or "handoff-after-intent") preChild.Should().BeEmpty();
        else AssertChild(preChild, seed.ChildId, seed.RunId);
        var initialStart = await outbox.GetStateAsync(seed.StartNotice, token);
        if (preIntent) initialStart.HasValue.Should().BeFalse();
        else initialStart.Value.Should().Be(cut == "handoff-after-intent" ? OutboxRecordState.Pending : OutboxRecordState.Dispatched);
        if (seed.JoinNotice is { } savedJoin)
        {
            (await outbox.GetStateAsync(savedJoin, token)).Value.Should().Be(cut == "handoff-after-join-ack"
                ? OutboxRecordState.Dispatched : OutboxRecordState.Claimed);
            if (cut == "handoff-after-join-ack") await AssertNoJoinRedeliveryAsync(outbox.Inner, savedJoin, token);
        }
        var reopened = await definition.GetRunAsync(seed.RunId, token);
        await host.StartAsync(token);
        if (seed.JoinNotice is { } expected && cut != "handoff-after-join-ack")
        {
            var reclaimed = await outbox.ReclaimedBeforeMark.Task.WaitAsync(token);
            reclaimed.OutboxRecordId.Should().Be(expected);
            reclaimed.DispatchAttempt.Should().Be(seed.JoinAttempt!.Value + 1);
            (await outbox.GetStateAsync(expected, token)).Value.Should().Be(OutboxRecordState.Claimed);
            var afterReplay = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(seed.RunId.Value), StreamVersion.Empty, token);
            if (committedJoin) afterReplay.Select(record => (record.StreamVersion, record.Kind)).Should().Equal(before.Select(record => (record.StreamVersion, record.Kind)));
            outbox.ReleaseReclaim.TrySetResult();
            await outbox.ReclaimAcknowledged.Task.WaitAsync(token);
            (await outbox.GetStateAsync(expected, token)).Value.Should().Be(OutboxRecordState.Dispatched);
            await AssertNoJoinRedeliveryAsync(outbox.Inner, expected, token);
        }
        var terminal = await reopened.WaitForTerminalAsync(token);
        terminal.Status.Should().Be(DagRunStatus.Succeeded);
        terminal.Nodes.Should().ContainSingle().Which.ChildInstanceId.Should().Be(seed.ChildId);
        (await reopened.GetOutputAsync(node, token)).Should().Be(new DagNodeOutputResult<int>.Available(42));
        Volatile.Read(ref maps).Should().Be(preIntent ? 1 : 0);
        var final = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(seed.RunId.Value), StreamVersion.Empty, token);
        AssertCutTail(final, false, true, seed.ChildId);
        var finalChild = await events.LoadTailAsync(new WorkflowStreamId(seed.ChildId), StreamVersion.Empty, token);
        AssertChild(finalChild, seed.ChildId, seed.RunId);
        if (cut == "handoff-after-intent")
        {
            var claim = await outbox.StartClaim.Task.WaitAsync(token);
            claim.OutboxRecordId.Should().Be(seed.StartNotice);
            claim.DispatchAttempt.Should().Be(1);
        }
        await host.StopAsync(token);
        var projected = await host.Services.GetRequiredService<IWorkflowProjectionStore>().ListLeaseRecoveryCandidatesAsync(token);
        projected.Select(instance => instance.InstanceId).Should().Equal(seed.ChildId);
        var anchor = InstanceId.Parse(seed.RunId.Value.ToString("D"));
        projected.Single().ParentInstanceId.Should().Be(anchor);
        projected.Single().RootInstanceId.Should().Be(anchor);
    }

    private static InstanceId ChildId(DagRunId run)
    {
        var text = $"orcacore-dag-child-v1\n{run.Value:D}\n0\n";
        var hex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
        if (hex.All(character => character == '0')) hex = hex[..31] + "1";
        return InstanceId.Parse(Guid.ParseExact(hex, "N").ToString("D"));
    }

    private static void AssertCutTail(IReadOnlyList<DagRunRecordV1> tail, bool beforeIntent, bool afterJoin, InstanceId childId)
    {
        var expected = beforeIntent ? new[] { DagRunRecordKindV1.Created } : afterJoin
            ? new[] { DagRunRecordKindV1.Created, DagRunRecordKindV1.InputAdmitted, DagRunRecordKindV1.ChildJoined, DagRunRecordKindV1.Terminal }
            : new[] { DagRunRecordKindV1.Created, DagRunRecordKindV1.InputAdmitted };
        tail.Select(record => record.Kind).Should().Equal(expected);
        if (!beforeIntent)
        {
            var admission = tail.Single(record => record.Kind == DagRunRecordKindV1.InputAdmitted).ChangedNodes.Single();
            admission.ChildInstanceId.Should().Be(childId);
            admission.InputWrite!.Bytes.Should().Equal("21"u8.ToArray());
        }
        if (afterJoin)
            tail.Single(record => record.Kind == DagRunRecordKindV1.ChildJoined).ChangedNodes.Single().OutputWrite!.Bytes.Should().Equal("42"u8.ToArray());
    }

    private static void AssertChild(IReadOnlyList<WorkflowEvent> tail, InstanceId childId, DagRunId run)
    {
        var started = tail.OfType<WorkflowStartedEvent>().Should().ContainSingle().Subject;
        started.InstanceId.Should().Be(childId);
        var parent = InstanceId.Parse(run.Value.ToString("D"));
        started.ParentInstanceId.Should().Be(parent);
        started.RootInstanceId.Should().Be(parent);
        started.InputPayload.Should().Equal("21"u8.ToArray());
        tail.OfType<WorkflowCompletedEvent>().Should().ContainSingle();
    }

    private static async Task AssertNoJoinRedeliveryAsync(IWorkflowOutboxStore inner, OutboxRecordId id, CancellationToken token)
    {
        var claim = await inner.ClaimAsync(new OutboxClaimRequest(100, DateTimeOffset.UtcNow.AddMinutes(10), TimeSpan.FromSeconds(2))
            { KindSelector = OutboxKindSelector.Including(JoinKind) }, token);
        claim.Should().BeEmpty("the isolated schema has no other child-join notices");
        (await inner.GetStateAsync(id, token)).Value.Should().Be(OutboxRecordState.Dispatched);
    }

    private sealed record Seed(string Cut, int ProcessId, DagRunId RunId, InstanceId ChildId, OutboxRecordId StartNotice,
        OutboxRecordId? JoinNotice, int? JoinAttempt, long Version);

    private sealed class HandoffOutbox(IWorkflowOutboxStore inner, string cut, bool recovering, OutboxRecordId? joinId) : IWorkflowOutboxStore
    {
        private readonly ConcurrentDictionary<OutboxRecordId, OutboxWrite> joins = new();
        internal IWorkflowOutboxStore Inner => inner;
        internal TaskCompletionSource<OutboxWrite> StartClaim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<OutboxWrite> JoinClaim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AfterJoinAck { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<OutboxWrite> ReclaimedBeforeMark { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseReclaim { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReclaimAcknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken token) =>
            throw new InvalidOperationException("The shipped pumps must claim through their lane.");
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            if (request.KindSelector?.Include is { } kinds)
            {
                if (!recovering && cut is "handoff-before-intent" or "handoff-after-intent" && kinds.Contains(StartKind))
                {
                    var filtered = kinds.Where(kind => kind != StartKind).ToArray();
                    if (filtered.Length == 0) return [];
                    request = request with { KindSelector = OutboxKindSelector.Including(filtered) };
                }
                if (kinds.Contains(JoinKind)) request = request with { LeaseDuration = TimeSpan.FromSeconds(2) };
            }
            var claimed = await inner.ClaimAsync(request, token);
            foreach (var write in claimed)
            {
                if (write.Kind == StartKind) StartClaim.TrySetResult(write);
                if (write.Kind == JoinKind)
                {
                    joins[write.OutboxRecordId] = write;
                    JoinClaim.TrySetResult(write);
                }
            }
            return claimed;
        }
        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            joins.TryGetValue(id, out var write);
            var isJoin = state == OutboxRecordState.Dispatched && write is not null;
            if (isJoin && recovering && id == joinId)
            {
                ReclaimedBeforeMark.TrySetResult(write!);
                await ReleaseReclaim.Task.WaitAsync(token);
            }
            var result = await inner.MarkAsync(id, attempt, state, token);
            if (result && isJoin && !recovering && cut == "handoff-after-join-ack")
            {
                AfterJoinAck.TrySetResult();
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            }
            if (result && isJoin && recovering && id == joinId) ReclaimAcknowledged.TrySetResult();
            return result;
        }
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) => inner.GetDispatchSnapshotAsync(id, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) => inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => inner.ReleaseAsync(id, attempt, token);
    }
}
