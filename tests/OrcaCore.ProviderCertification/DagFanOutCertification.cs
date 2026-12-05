using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Dag;
using OrcaCore.Hosting.Tests;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task NoLookAheadAcrossLargeFanOutAsync(IServiceCollection provider, CancellationToken token)
    {
        var callerToken = token;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        token = deadline.Token;
        const int dependentCount = 10_000;
        var watch = Stopwatch.StartNew();
        var hold = new FanOutGate();
        var mappings = 0;
        var markerMappings = 0;
        var markerMapped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryEntries = 0;
        Guid target = default;
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Then<FanOutGate>().End(value => value.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var root = graph.Node(DagNodeId.Create("root"), child.Reference).MapInput(_ => 0);
        for (var i = 0; i < dependentCount; i++)
        {
            graph.Node(DagNodeId.Create($"dependent-{i:D5}"), child.Reference).DependsOn(root).MapInput(_ =>
            {
                Interlocked.Increment(ref mappings);
                return 1;
            });
        }
        var plan = graph.Build();
        var markerGraph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        markerGraph.Node(DagNodeId.Create("marker"), child.Reference).MapInput(_ =>
        {
            Interlocked.Increment(ref markerMappings);
            markerMapped.TrySetResult();
            return 2;
        });
        var probe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                var record = batch.DagRun?.Records.FirstOrDefault(record => record.RunId == target &&
                    record.Kind == DagRunRecordKindV1.ChildJoined && record.ChangedNodes.Any(node => node.Ordinal == 0));
                if (record != null)
                {
                    joined.TrySetResult();
                }
            },
            BeforeDiscovery = _ =>
            {
                if (hold.Entered.Task.IsCompleted && Interlocked.Increment(ref discoveryEntries) == 2)
                    fullPass.TrySetResult();
                return Task.CompletedTask;
            }
        };
        provider.AddSingleton(hold);
        using var host = FacadeHost(provider, probe, child, dagLimit: 1);
        var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var markers = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(markerGraph.Build()).GetHandleOrThrow();
        await host.StartAsync(token);
        var stage = "start run";
        DagRunHandle? marker = null;
        try
        {
            var run = (await definition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("large-fanout-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            stage = "root child entry";
            await hold.RootEntered.Task.WaitAsync(token);
            hold.RootRelease.TrySetResult();
            stage = "root join";
            await joined.Task.WaitAsync(token);
            stage = "dependent child entry";
            await hold.Entered.Task.WaitAsync(token);
            stage = "completed discovery pass";
            await fullPass.Task.WaitAsync(token);
            stage = "marker run";
            marker = (await markers.StartOrGetAsync(0,
                StartIdempotencyKey.Create("fanout-marker-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            stage = "marker mapping";
            await markerMapped.Task.WaitAsync(token);
            Assert.Equal(1, Volatile.Read(ref markerMappings));
            stage = "final assertions";
            var snapshot = await FacadeReadAsync(probe.Inner, target, token);
            Assert.Equal(dependentCount + 1, snapshot.Nodes.Count);
            Assert.Equal(DagNodeStateV1.Succeeded, snapshot.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.StartAuthorized, snapshot.Nodes[1].State);
            Assert.All(snapshot.Nodes.Skip(2), node => Assert.Equal(DagNodeStateV1.Ready, node.State));
            Assert.Equal(1, Volatile.Read(ref mappings));
            var tail = await probe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(target), StreamVersion.Empty, token);
            var admissions = tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes).Ordinal).ToArray();
            Assert.Equal(new[] { 0, 1 }, admissions);
            Assert.Equal(1, Volatile.Read(ref mappings));
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            var markerEvidence = "not created";
            if (marker != null)
            {
                try
                {
                    using var inspection = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    var markerState = await FacadeReadAsync(probe.Inner, marker.RunId.Value, inspection.Token);
                    var markerTail = await probe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(marker.RunId.Value), StreamVersion.Empty, inspection.Token);
                    markerEvidence = $"state={markerState.State}, nodes={string.Join(',', markerState.Nodes.Select(node => node.State))}, " +
                        $"tail={string.Join(',', markerTail.Select(record => record.Kind))}";
                }
                catch (Exception inspectionError) { markerEvidence = $"inspection failed: {inspectionError.GetType().Name}"; }
            }
            throw new TimeoutException($"Fan-out certification timed out at {stage} after {watch.Elapsed.TotalSeconds:F1}s; " +
                $"marker mappings={Volatile.Read(ref markerMappings)}, marker {markerEvidence}.", error);
        }
        finally
        {
            // Stop the scheduler before releasing the held child; do not drain the fan-out.
            hold.RootRelease.TrySetResult();
            try { await StopFacadeHost(host); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            Console.WriteLine($"10,000-node fan-out certification elapsed {watch.Elapsed.TotalSeconds:F1}s");
        }
    }

    private sealed class FanOutGate : IStep<int>
    {
        internal TaskCompletionSource RootEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RootRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            if (context.State == 0)
            {
                RootEntered.TrySetResult();
                await RootRelease.Task.WaitAsync(token);
            }
            else if (context.State == 1)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return new StepResult.Completed();
        }
    }
}
