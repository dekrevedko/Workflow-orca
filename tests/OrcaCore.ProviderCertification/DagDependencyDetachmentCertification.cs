using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Hosting.Tests;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public sealed class DetachedDependencyPayload
    {
        public int Value { get; set; }
    }

    public static async Task UsesOnlyDirectDetachedResultfulOutputsAsync(Func<IServiceCollection> provider, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        token = timeout.Token;
        var resultful = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => new DetachedDependencyPayload { Value = state.Value }).Build();
        var resultless = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End().Build();
        var consumer = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var first = graph.Node(DagNodeId.Create("first"), resultful.Reference).MapInput(_ => 11);
        var second = graph.Node(DagNodeId.Create("second"), resultful.Reference).MapInput(_ => 7);
        var prerequisite = graph.Node(DagNodeId.Create("resultless"), resultless.Reference).MapInput(_ => 0);
        var unrelated = graph.Node(DagNodeId.Create("unrelated"), resultful.Reference).MapInput(_ => 99);
        var firstObserved = new TaskCompletionSource<(int A, int B)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondObserved = new TaskCompletionSource<(int A, int B)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCalls = 0;
        var secondCalls = 0;
        var mutating = graph.Node(DagNodeId.Create("mutating"), consumer.Reference).DependsOn(first, second, prerequisite).MapInput(input =>
        {
            Interlocked.Increment(ref firstCalls);
            var a = input.OutputOf(first);
            var b = input.OutputOf(second);
            firstObserved.TrySetResult((a.Value, b.Value));
            a.Value = 111;
            return a.Value + b.Value;
        });
        var observing = graph.Node(DagNodeId.Create("observing"), consumer.Reference).DependsOn(first, second, prerequisite).MapInput(input =>
        {
            Interlocked.Increment(ref secondCalls);
            var a = input.OutputOf(first);
            var b = input.OutputOf(second);
            secondObserved.TrySetResult((a.Value, b.Value));
            return a.Value + b.Value;
        });
        var terminalCommitted = NewSignal();
        Guid target = default;
        var probe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records.FirstOrDefault(record => record.Kind == DagRunRecordKindV1.Created) is { } created)
                    target = created.RunId;
                if (batch.DagRun?.Records.Any(record => record.RunId == target && record.Kind == DagRunRecordKindV1.Terminal &&
                    record.State == DagRunStateV1.Succeeded) == true) terminalCommitted.TrySetResult();
            }
        };
        using var host = FacadeHost(provider(), probe, dagLimit: 1,
            configureEngine: engine => engine.AddWorkflow(resultful).AddWorkflow(resultless).AddWorkflow(consumer));
        var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
        await host.StartAsync(token);
        try
        {
            var run = (await definition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("dependency-detachment-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            await terminalCommitted.Task.WaitAsync(token);
            var terminal = await run.WaitForTerminalAsync(token);
            Assert.Equal(DagRunStatus.Succeeded, terminal.Status);
            Assert.All(terminal.Nodes, item => Assert.Equal(DagNodeStatus.Succeeded, item.Status));
            Assert.Equal((11, 7), await firstObserved.Task.WaitAsync(token));
            Assert.Equal((11, 7), await secondObserved.Task.WaitAsync(token));
            Assert.Equal(1, Volatile.Read(ref firstCalls));
            Assert.Equal(1, Volatile.Read(ref secondCalls));
            Assert.False(terminal.Nodes[2].OutputAvailable);
            Assert.Equal(new DagNodeOutputResult<int>.Available(118), await run.GetOutputAsync(mutating, token));
            Assert.Equal(new DagNodeOutputResult<int>.Available(18), await run.GetOutputAsync(observing, token));
            Assert.Equal(99, Assert.IsType<DagNodeOutputResult<DetachedDependencyPayload>.Available>(await run.GetOutputAsync(unrelated, token)).Output.Value);
            var publicA = Assert.IsType<DagNodeOutputResult<DetachedDependencyPayload>.Available>(await run.GetOutputAsync(first, token)).Output;
            Assert.Equal(11, publicA.Value);
            publicA.Value = 999;
            Assert.Equal(11, Assert.IsType<DagNodeOutputResult<DetachedDependencyPayload>.Available>(await run.GetOutputAsync(first, token)).Output.Value);

            var stream = WorkflowStreamId.ForDagRun(target);
            var tail = await probe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            var admissions = tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => (Record: record, Change: Assert.Single(record.ChangedNodes))).ToArray();
            Assert.Equal(Enumerable.Range(0, 6), admissions.Select(item => item.Change.Ordinal));
            var unrelatedJoin = Assert.Single(tail, record => record.Kind == DagRunRecordKindV1.ChildJoined &&
                record.ChangedNodes.Any(node => node.Ordinal == 3));
            Assert.True(unrelatedJoin.StreamVersion.Value < admissions[4].Record.StreamVersion.Value);
            Assert.True(unrelatedJoin.StreamVersion.Value < admissions[5].Record.StreamVersion.Value);
            var firstJoin = Assert.Single(tail, record => record.Kind == DagRunRecordKindV1.ChildJoined &&
                record.ChangedNodes.Any(node => node.Ordinal == 0));
            var firstOutput = Assert.Single(firstJoin.ChangedNodes).OutputWrite!;
            Assert.True(firstOutput.IsPresent);
            Assert.Equal(11, JsonSerializer.Deserialize<DetachedDependencyPayload>(firstOutput.Bytes)!.Value);
            var secondJoin = Assert.Single(tail, record => record.Kind == DagRunRecordKindV1.ChildJoined &&
                record.ChangedNodes.Any(node => node.Ordinal == 1));
            Assert.Equal(7, JsonSerializer.Deserialize<DetachedDependencyPayload>(Assert.Single(secondJoin.ChangedNodes).OutputWrite!.Bytes)!.Value);
            var noResultJoin = Assert.Single(tail, record => record.Kind == DagRunRecordKindV1.ChildJoined &&
                record.ChangedNodes.Any(node => node.Ordinal == 2));
            Assert.Null(Assert.Single(noResultJoin.ChangedNodes, node => node.Ordinal == 2).OutputWrite);
            var stored = await FacadeReadAsync(probe.Inner, target, token);
            Assert.Equal(new[] { 0, 1, 2 }, stored.Graph.Nodes[4].DirectDependencies);
            Assert.Equal(new[] { 0, 1, 2 }, stored.Graph.Nodes[5].DirectDependencies);
            Assert.Null(stored.Graph.Nodes[2].OutputContractKey);
            Assert.Null(stored.Nodes[2].Output);
            Assert.Equal(11, JsonSerializer.Deserialize<DetachedDependencyPayload>(stored.Nodes[0].Output!.Bytes)!.Value);
            Assert.Equal(firstOutput.Fingerprint, stored.Nodes[0].Output!.Fingerprint);
            Assert.Equal("118"u8.ToArray(), admissions[4].Change.InputWrite!.Bytes);
            Assert.Equal("18"u8.ToArray(), admissions[5].Change.InputWrite!.Bytes);
            for (var ordinal = 4; ordinal <= 5; ordinal++)
            {
                var id = terminal.Nodes[ordinal].ChildInstanceId!;
                Assert.Equal(id, admissions[ordinal].Change.ChildInstanceId);
                var childTail = await probe.Inner.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
                var started = Assert.Single(childTail.OfType<WorkflowStartedEvent>());
                Assert.Equal(admissions[ordinal].Change.InputWrite!.Bytes, started.InputPayload);
            }
        }
        finally { await StopFacadeHost(host); }
    }
}
