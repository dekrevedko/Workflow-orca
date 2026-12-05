using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using OrcaCore.Hosting.Tests;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task SlowMappingDoesNotHoldTurnAsync(IServiceCollection provider, Func<DateTimeOffset> now,
        Action<TimeSpan> advance, Action<IServiceProvider>? configureStore, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        token = timeout.Token;
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mapperEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admissionReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joinReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseMapper = new ManualResetEventSlim();
        var gate = new FacadeGate(releaseChild.Task);
        var maps = 0;
        Guid target = default;
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Then<FacadeGate>().End(value => value.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create("first"), child.Reference).MapInput(input => input.RunInput);
        var slow = graph.Node(DagNodeId.Create("slow"), child.Reference).MapInput(input =>
        {
            Interlocked.Increment(ref maps);
            mapperEntered.TrySetResult();
            releaseMapper.Wait(token);
            return input.RunInput + 1;
        });
        var probe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records.FirstOrDefault(record => record.Kind == DagRunRecordKindV1.Created) is { } created)
                    target = created.RunId;
                if (batch.DagRun?.Records.Any(record => record.RunId == target &&
                    record.Kind == DagRunRecordKindV1.InputAdmitted &&
                    record.ChangedNodes.Any(node => node.Ordinal == 0)) == true)
                    admitted.TrySetResult();
                if (batch.DagRun?.Records.Any(record => record.RunId == target &&
                    record.Kind == DagRunRecordKindV1.ChildJoined &&
                    record.ChangedNodes.Any(node => node.Ordinal == 0)) == true)
                    joined.TrySetResult();
            },
            AfterLeaseRelease = fence =>
            {
                if (fence.RunId != target) return;
                if (joined.Task.IsCompleted) joinReleased.TrySetResult();
                else if (admitted.Task.IsCompleted) admissionReleased.TrySetResult();
            }
        };
        using var host = FacadeHost(provider, probe, child, gate, dagLimit: 2);
        configureStore?.Invoke(host.Services);
        var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
        await host.StartAsync(token);
        try
        {
            var run = (await definition.StartOrGetAsync(17,
                StartIdempotencyKey.Create("slow-mapping-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            await gate.Entered.Task.WaitAsync(token);
            await mapperEntered.Task.WaitAsync(token);
            await admissionReleased.Task.WaitAsync(token);
            var held = await FacadeReadAsync(probe.Inner, target, token);
            Assert.Equal(DagNodeStateV1.StartAuthorized, held.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.Ready, held.Nodes[1].State);
            Assert.Null(held.Nodes[1].Input);
            Assert.Null(held.Nodes[1].ChildInstanceId);
            Assert.Equal(1, Volatile.Read(ref maps));

            async Task<DagRunLeaseResultV1> AcquireAndReleaseAsync()
            {
                var request = new DagRunLeaseRequestV1(target, Guid.NewGuid(), Guid.NewGuid(),
                    DagRunLeasePurposeV1.Admission, null, TimeSpan.FromSeconds(5));
                var result = await probe.Inner.AcquireDagRunLeaseAsync(request, token);
                Assert.Equal(DagRunLeaseOutcomeV1.Granted, result.Outcome);
                var fence = Assert.IsType<DagRunFenceV1>(result.Fence);
                Assert.Equal(DagRunLeaseOutcomeV1.Released,
                    (await probe.Inner.ReleaseDagRunLeaseAsync(fence, token)).Outcome);
                return result;
            }

            var first = await AcquireAndReleaseAsync();
            releaseChild.TrySetResult();
            await joined.Task.WaitAsync(token);
            await joinReleased.Task.WaitAsync(token);
            var progressed = await FacadeReadAsync(probe.Inner, target, token);
            Assert.Equal(DagNodeStateV1.Succeeded, progressed.Nodes[0].State);
            Assert.Equal(DagNodeStateV1.Ready, progressed.Nodes[1].State);
            Assert.Equal(1, Volatile.Read(ref maps));
            var hardDeadline = Assert.IsType<DateTimeOffset>(first.HardDeadline);
            var beforeAdvance = now();
            var beyondDeadline = hardDeadline - beforeAdvance + TimeSpan.FromSeconds(1);
            var minimum = TimeSpan.FromSeconds(16);
            advance(beyondDeadline > minimum ? beyondDeadline : minimum);
            Assert.True(now() - beforeAdvance > TimeSpan.FromSeconds(15));
            Assert.True(now() > hardDeadline);
            var second = await AcquireAndReleaseAsync();
            Assert.True(second.Fence!.Token > first.Fence!.Token);
            Assert.Equal(1, Volatile.Read(ref maps));

            releaseMapper.Set();
            var terminal = await run.WaitForTerminalAsync(token);
            Assert.Equal(DagRunStatus.Succeeded, terminal.Status);
            Assert.Equal(new DagNodeOutputResult<int>.Available(18), await run.GetOutputAsync(slow, token));
            Assert.Equal(1, Volatile.Read(ref maps));
            var tail = await probe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(target), StreamVersion.Empty, token);
            var admissions = tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes)).ToArray();
            Assert.Equal(new[] { 0, 1 }, admissions.Select(node => node.Ordinal));
            Assert.Equal("18"u8.ToArray(), admissions[1].InputWrite!.Bytes);
            var starts = await probe.Inner.LoadTailAsync(new WorkflowStreamId(terminal.Nodes[1].ChildInstanceId!), StreamVersion.Empty, token);
            Assert.Single(starts.OfType<WorkflowStartedEvent>());
        }
        finally
        {
            releaseChild.TrySetResult();
            releaseMapper.Set();
            await StopFacadeHost(host);
        }
    }
}
