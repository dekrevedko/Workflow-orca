using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DagFacadeTests
{
    [Fact]
    public async Task CancellationPreservesMixedOutcomesUntilWaitingChildJoins()
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var failed = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(FailMixedChild).End(state => state.Value).Build();
        var waiting = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value)
            .Wait(WorkflowEventContract.Create(EventName.Create("mixed-cancellation-wait"), EventContractVersion.Initial),
                _ => CorrelationId.Create("mixed-cancellation"))
            .End(state => state.Value).Build();
        var plain = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var first = graph.Node(DagNodeId.Create("failed"), failed.Reference).MapInput(c => c.RunInput);
        var blocked = graph.Node(DagNodeId.Create("blocked"), plain.Reference).DependsOn(first).MapInput(c => c.RunInput);
        graph.Node(DagNodeId.Create("transitive"), plain.Reference).DependsOn(blocked).MapInput(c => c.RunInput);
        graph.Node(DagNodeId.Create("waiting"), waiting.Reference).MapInput(c => c.RunInput);
        var ready = graph.Node(DagNodeId.Create("ready"), plain.Reference).MapInput(c => c.RunInput);
        graph.Node(DagNodeId.Create("pending"), plain.Reference).DependsOn(ready).MapInput(c => c.RunInput);
        var probe = new MixedCancellationProbe();
        using var host = CreateHost(1, services => Decorate(services, probe), failed, waiting, plain);
        await host.StartAsync(token);
        try
        {
            var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
            var run = (await definition.StartOrGetAsync(17, StartIdempotencyKey.Create("mixed-cancellation"), token)).GetHandleOrThrow();
            await probe.WaitRegistered.Task.WaitAsync(token);
            var before = await run.GetSnapshotAsync(token);
            before.Nodes.Select(n => n.Status).Should().Equal(DagNodeStatus.Failed, DagNodeStatus.DependencyBlocked,
                DagNodeStatus.DependencyBlocked, DagNodeStatus.Running, DagNodeStatus.Ready, DagNodeStatus.Pending);
            probe.Target = before.Nodes[3].ChildInstanceId;
            probe.Target.Should().NotBeNull();
            (await run.RequestCancellationAsync(token)).Should().Be(DagCancellationRequestStatus.Requested);
            await probe.CancelTerminalEntered.Task.WaitAsync(token);
            var childHistory = await probe.LoadTailAsync(new WorkflowStreamId(probe.Target!), StreamVersion.Empty, token);
            childHistory.OfType<WorkflowWaitRegisteredEvent>().Should().ContainSingle();
            childHistory.OfType<WorkflowCancellationRequestedEvent>().Should().ContainSingle();
            childHistory.OfType<WorkflowTerminalEvent>().Should().BeEmpty();
            var projection = await host.Services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(probe.Target!, token);
            projection.HasValue.Should().BeTrue();
            projection.Value.Status.Should().Be(WorkflowInstanceStatus.CancellationRequested);
            var heldBatch = probe.HeldBatch!;
            heldBatch.StreamId.InstanceId.Should().Be(probe.Target);
            heldBatch.Events.OfType<WorkflowTerminalEvent>().Should().ContainSingle()
                .Which.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
            var cut = await run.GetSnapshotAsync(token);
            cut.Status.Should().Be(DagRunStatus.CancellationRequested);
            cut.CompletedAt.Should().BeNull();
            cut.Nodes.Select(n => n.Status).Should().Equal(DagNodeStatus.Failed, DagNodeStatus.DependencyBlocked,
                DagNodeStatus.DependencyBlocked, DagNodeStatus.CancellationRequested, DagNodeStatus.Cancelled, DagNodeStatus.Cancelled);
            cut.Nodes.Skip(4).Should().OnlyContain(n => n.ChildInstanceId == null && n.MappedInputFingerprint == null);
            cut.Nodes[0].Failure.Should().NotBeNull();
            cut.Nodes[0].Failure.Should().BeEquivalentTo(before.Nodes[0].Failure);
            cut.Nodes.Take(3).Should().BeEquivalentTo(before.Nodes.Take(3), options => options.WithStrictOrdering());
            probe.ReleaseCancelTerminal.TrySetResult();
            var terminal = await run.WaitForTerminalAsync(token);
            terminal.Status.Should().Be(DagRunStatus.Cancelled);
            terminal.CompletedAt.Should().NotBeNull();
            terminal.Nodes.Select(n => n.Status).Should().Equal(DagNodeStatus.Failed, DagNodeStatus.DependencyBlocked,
                DagNodeStatus.DependencyBlocked, DagNodeStatus.Cancelled, DagNodeStatus.Cancelled, DagNodeStatus.Cancelled);
            terminal.Nodes.Select(n => n.NodeId.Value).Should().Equal("failed", "blocked", "transitive", "waiting", "ready", "pending");
            terminal.Nodes.Select(n => n.AuthoredOrdinal).Should().Equal(0, 1, 2, 3, 4, 5);
            terminal.Nodes.Should().OnlyContain(n => n.CompletedAt != null && !n.OutputAvailable);
            terminal.Nodes[0].Failure.Should().NotBeNull();
            terminal.Nodes[0].Failure.Should().BeEquivalentTo(before.Nodes[0].Failure);
            terminal.Nodes[3].ChildInstanceId.Should().Be(cut.Nodes[3].ChildInstanceId);
            var journal = await probe.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId.Value), StreamVersion.Empty, token);
            journal.Where(r => r.Kind == DagRunRecordKindV1.InputAdmitted).SelectMany(r => r.ChangedNodes)
                .Select(n => n.Ordinal).Should().Equal(0, 3);
            journal.Where(r => r.Kind == DagRunRecordKindV1.ChildJoined && r.ChangedNodes.Any(n => n.Ordinal == 3))
                .Should().ContainSingle();
        }
        finally { probe.ReleaseCancelTerminal.TrySetResult(); await StopAsync(host); }
    }

    private static int FailMixedChild(int _) => throw new InvalidOperationException("intentional child failure");

    private sealed class MixedCancellationProbe : DagEventStoreProbe
    {
        internal TaskCompletionSource WaitRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancelTerminalEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCancelTerminal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal InstanceId? Target { get; set; }
        internal ProviderCommitBatch? HeldBatch { get; private set; }

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            if (Target is { } target && batch.StreamId == new WorkflowStreamId(target) &&
                batch.Events.OfType<WorkflowTerminalEvent>().Any(e => e.Status == WorkflowInstanceStatus.Cancelled))
            {
                HeldBatch = batch;
                CancelTerminalEntered.TrySetResult();
                await ReleaseCancelTerminal.Task.WaitAsync(token);
            }
            var result = await base.AppendAsync(batch, token);
            if (result.IsSuccess && batch.Events.OfType<WorkflowWaitRegisteredEvent>().Any()) WaitRegistered.TrySetResult();
            return result;
        }
    }
}
