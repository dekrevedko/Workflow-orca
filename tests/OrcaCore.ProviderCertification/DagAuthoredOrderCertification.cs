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
}
