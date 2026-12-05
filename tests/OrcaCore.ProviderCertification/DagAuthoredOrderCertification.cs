using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Dag;
using OrcaCore.Hosting.Tests;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task AuthoredReadyOrderAsync(Func<IServiceCollection> provider, bool secondHost, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        token = deadline.Token;
        using var releaseMapper = new ManualResetEventSlim();
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new FacadeGate(releaseChild.Task);
        var mapperEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mapperContext = new AsyncLocal<bool>();
        var fastCalls = 0;
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Then<FacadeGate>().End(value => value.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create("first"), child.Reference).MapInput(value =>
        {
            mapperContext.Value = true;
            mapperEntered.TrySetResult();
            releaseMapper.Wait(token);
            return value.RunInput;
        });
        graph.Node(DagNodeId.Create("second"), child.Reference).MapInput(value =>
        {
            Interlocked.Increment(ref fastCalls);
            return value.RunInput + 1;
        });
        var plan = graph.Build();
        Guid target = default;
        long initialVersion = 0;
        var before = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var full = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        DagEventStoreProbe Probe(int index) => new()
        {
            RewriteCheckpoint = checkpoint =>
            {
                if (checkpoint.RunId == target && !mapperContext.Value)
                {
                    if (Volatile.Read(ref initialVersion) == 0) before[index].TrySetResult();
                    else if (checkpoint.StreamVersion.Value > Volatile.Read(ref initialVersion)) full[index].TrySetResult();
                }
                return checkpoint;
            }
        };
        // Initialize the provider schema before seeding the graph. The scheduler
        // hosts start afterward so both must discover the same ready roots.
        await using var storage = provider().BuildServiceProvider();
        foreach (var initializer in storage.GetServices<IHostedService>())
            await initializer.StartAsync(token);

        var firstProbe = Probe(0);
        var secondProbe = Probe(1);
        using var first = FacadeHost(provider(), firstProbe, child, gate);
        using var second = secondHost ? FacadeHost(provider(), secondProbe, child, gate) : null;
        var firstDefinition = first.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        second?.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var run = (await firstDefinition.StartOrGetAsync(41,
            StartIdempotencyKey.Create("authored-order-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
        target = run.RunId.Value;
        await first.StartAsync(token);
        if (second != null) await second.StartAsync(token);
        try
        {
            await mapperEntered.Task.WaitAsync(token);
            await before[0].Task.WaitAsync(token);
            if (secondHost) await before[1].Task.WaitAsync(token);
            var initial = await FacadeReadAsync(firstProbe.Inner, target, token);
            Assert.All(initial.Nodes, node => Assert.Equal(DagNodeStateV1.Ready, node.State));
            Assert.Equal(0, Volatile.Read(ref fastCalls));
            Volatile.Write(ref initialVersion, initial.StreamVersion.Value);
            releaseMapper.Set();
            await gate.Entered.Task.WaitAsync(token);
            await full[0].Task.WaitAsync(token);
            if (secondHost) await full[1].Task.WaitAsync(token);
            var held = await FacadeReadAsync(firstProbe.Inner, target, token);
            Assert.Equal(DagNodeStateV1.StartAuthorized, held.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.Ready, held.Nodes[1].State);
            Assert.Equal(0, Volatile.Read(ref fastCalls));
            releaseChild.TrySetResult();
            Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(token)).Status);
            var stream = WorkflowStreamId.ForDagRun(target);
            var tail = await firstProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            var admissions = tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes)).ToArray();
            Assert.Equal(new[] { 0, 1 }, admissions.Select(node => node.Ordinal));
            Assert.InRange(Volatile.Read(ref fastCalls), 1, secondHost ? 2 : 1);
            foreach (var admission in admissions)
            {
                Assert.NotNull(admission.ChildInstanceId);
                var childEvents = await firstProbe.Inner.LoadTailAsync(new WorkflowStreamId(admission.ChildInstanceId!), StreamVersion.Empty, token);
                Assert.Single(childEvents.OfType<WorkflowStartedEvent>());
            }
        }
        finally
        {
            releaseMapper.Set();
            releaseChild.TrySetResult();
            if (second != null) await StopFacadeHost(second);
            await StopFacadeHost(first);
        }
    }

    public static async Task LowerReadyInvalidatesHigherMappingAsync(IServiceCollection provider, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        token = deadline.Token;
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var higherEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseHigher = new ManualResetEventSlim();
        var gate = new FacadeGate(releaseChild.Task);
        var mapped = new ConcurrentQueue<int>();
        var active = 0;
        var overlapped = 0;
        var higherCalls = 0;
        int Map(int ordinal, Func<int> body)
        {
            if (Interlocked.Increment(ref active) != 1) Interlocked.Exchange(ref overlapped, 1);
            try { mapped.Enqueue(ordinal); return body(); }
            finally { Interlocked.Decrement(ref active); }
        }

        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Then<FacadeGate>().End(value => value.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var root = graph.Node(DagNodeId.Create("first"), child.Reference)
            .MapInput(value => Map(0, () => value.RunInput));
        graph.Node(DagNodeId.Create("dependent"), child.Reference).DependsOn(root)
            .MapInput(value => Map(1, () => value.RunInput));
        graph.Node(DagNodeId.Create("independent"), child.Reference).MapInput(value => Map(2, () =>
        {
            var attempt = Interlocked.Increment(ref higherCalls);
            if (attempt == 1)
            {
                higherEntered.TrySetResult();
                releaseHigher.Wait(token);
            }
            return value.RunInput + attempt;
        }));
        Guid target = default;
        var probe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records.Any(record => record.RunId == target &&
                    record.Kind == DagRunRecordKindV1.ChildJoined &&
                    record.ChangedNodes.Any(node => node.Ordinal == 0)) == true)
                    joined.TrySetResult();
            }
        };
        var plan = graph.Build();
        using var host = FacadeHost(provider, probe, child, gate, dagLimit: 2);
        var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        await host.StartAsync(token);
        try
        {
            var run = (await definition.StartOrGetAsync(40,
                StartIdempotencyKey.Create("stale-rank-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            await gate.Entered.Task.WaitAsync(token);
            await higherEntered.Task.WaitAsync(token);
            var held = await FacadeReadAsync(probe.Inner, target, token);
            Assert.Equal(DagNodeStateV1.StartAuthorized, held.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.Pending, held.Nodes[1].State);
            Assert.Equal(DagNodeStateV1.Ready, held.Nodes[2].State);
            var live = await run.GetSnapshotAsync(token);
            Assert.Equal(run.RunId, live.RunId);
            Assert.Equal(plan.DefinitionId, live.DefinitionId);
            Assert.Equal(plan.DefinitionVersion, live.DefinitionVersion);
            Assert.Equal(plan.DefinitionFingerprint, live.DefinitionFingerprint);
            Assert.Equal(DagRunStatus.Running, live.Status);
            Assert.Equal(held.CreatedAt, live.StartedAt);
            Assert.Null(live.CompletedAt);
            Assert.Equal(new[] { "first", "dependent", "independent" }, live.Nodes.Select(node => node.NodeId.Value));
            Assert.Equal(new[] { 0, 1, 2 }, live.Nodes.Select(node => node.AuthoredOrdinal));
            Assert.Equal(new[] { DagNodeStatus.Running, DagNodeStatus.Pending, DagNodeStatus.Ready },
                live.Nodes.Select(node => node.Status));
            Assert.Equal("first", Assert.Single(live.Nodes[1].Dependencies).Value);
            Assert.Empty(live.Nodes[0].Dependencies);
            Assert.Empty(live.Nodes[2].Dependencies);
            Assert.Equal(held.Nodes[0].ChildInstanceId, live.Nodes[0].ChildInstanceId);
            Assert.NotNull(live.Nodes[0].MappedInputFingerprint);
            Assert.Equal(held.Nodes[0].ReadyAt, live.Nodes[0].ReadyAt);
            Assert.Equal(held.Nodes[0].StartedAt, live.Nodes[0].StartedAt);
            Assert.All(live.Nodes, node =>
            {
                Assert.Null(node.CompletedAt);
                Assert.Null(node.Failure);
                Assert.False(node.OutputAvailable);
            });
            foreach (var node in live.Nodes.Skip(1))
            {
                Assert.Null(node.ChildInstanceId);
                Assert.Null(node.MappedInputFingerprint);
                Assert.Null(node.StartedAt);
            }

            releaseChild.TrySetResult();
            await joined.Task.WaitAsync(token);
            var ready = await FacadeReadAsync(probe.Inner, target, token);
            Assert.Equal(DagNodeStateV1.Succeeded, ready.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.Ready, ready.Nodes[1].State);
            Assert.Equal(DagNodeStateV1.Ready, ready.Nodes[2].State);
            releaseHigher.Set();
            Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(token)).Status);
            var tail = await probe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(target), StreamVersion.Empty, token);
            var admissions = tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes)).ToArray();
            Assert.Equal(new[] { 0, 1, 2 }, admissions.Select(node => node.Ordinal));
            Assert.Equal(new[] { 0, 2, 1, 2 }, mapped.ToArray());
            Assert.Equal(2, Volatile.Read(ref higherCalls));
            Assert.Equal(0, Volatile.Read(ref overlapped));
            Assert.Equal("42"u8.ToArray(), admissions[2].InputWrite!.Bytes);
            var final = await FacadeReadAsync(probe.Inner, target, token);
            Assert.Equal("42"u8.ToArray(), final.Nodes[2].Input!.Bytes);
        }
        finally
        {
            releaseChild.TrySetResult();
            releaseHigher.Set();
            await StopFacadeHost(host);
        }
    }

}
