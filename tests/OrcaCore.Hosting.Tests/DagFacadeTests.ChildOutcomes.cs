using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DagFacadeTests
{
    [Theory]
    [InlineData(WorkflowInstanceStatus.Failed, "CHILD_FAILED")]
    [InlineData(WorkflowInstanceStatus.TimedOut, "CHILD_TIMED_OUT")]
    [InlineData(WorkflowInstanceStatus.Terminated, "CHILD_TERMINATED")]
    [InlineData(WorkflowInstanceStatus.Cancelled, "CHILD_CANCELLED")]
    public async Task NonSuccessChildOutcomes_BlockDescendantsAndPreserveIndependentWork(
        WorkflowInstanceStatus childStatus, string failureCode)
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var workflowLimit = TimeSpan.FromMinutes(5);
        var blockedWait = WorkflowEventContract.Create(EventName.Create("dag-outcome-wait"), EventContractVersion.Initial);
        var subjectBuilder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => childStatus == WorkflowInstanceStatus.Failed
                ? throw new InvalidOperationException("The authored child Init failed.")
                : value);
        if (childStatus == WorkflowInstanceStatus.TimedOut)
            subjectBuilder.CompleteWithin(workflowLimit);
        if (childStatus != WorkflowInstanceStatus.Failed)
            subjectBuilder.Wait(blockedWait, _ => CorrelationId.Create("dag-outcome"));
        var subject = subjectBuilder.End(state => state.Value).Build();
        var succeeding = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();

        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var root = graph.Node(DagNodeId.Create("z-subject"), subject.Reference).MapInput(input => input.RunInput);
        var direct = graph.Node(DagNodeId.Create("a-blocked"), succeeding.Reference)
            .DependsOn(root).MapInput(input => input.OutputOf(root));
        graph.Node(DagNodeId.Create("c-transitive"), succeeding.Reference)
            .DependsOn(direct).MapInput(input => input.OutputOf(direct));
        var independent = graph.Node(DagNodeId.Create("b-independent"), succeeding.Reference).MapInput(input => input.RunInput + 1);
        var parked = new TaskCompletionSource<InstanceId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                if (batch.Events.OfType<WorkflowWaitRegisteredEvent>().SingleOrDefault() is { } wait)
                    parked.TrySetResult(wait.InstanceId);
            }
        };
        var clock = new DagOutcomeClock();
        using var host = CreateHost(1, services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            Decorate(services, probe);
        }, subject, succeeding);
        await host.StartAsync(token);
        try
        {
            var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
            var run = (await definition.StartOrGetAsync(7, StartIdempotencyKey.Create("non-success-child"), token)).GetHandleOrThrow();
            if (childStatus != WorkflowInstanceStatus.Failed)
            {
                var parkedId = await parked.Task.WaitAsync(token);
                var handles = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
                var child = await handles.GetRequiredHandle(subject.Reference).GetInstanceAsync(parkedId, token);
                switch (childStatus)
                {
                    case WorkflowInstanceStatus.TimedOut: clock.Advance(workflowLimit); break;
                    case WorkflowInstanceStatus.Terminated: await child.TerminateAsync(token); break;
                    case WorkflowInstanceStatus.Cancelled: await child.RequestCancellationAsync(token); break;
                }
            }

            var terminal = await run.WaitForTerminalAsync(token);
            terminal.Status.Should().Be(DagRunStatus.Failed);
            terminal.Nodes.Select(node => node.NodeId.Value)
                .Should().Equal("z-subject", "a-blocked", "c-transitive", "b-independent");
            terminal.Nodes.Select(node => node.AuthoredOrdinal).Should().Equal(0, 1, 2, 3);
            terminal.Nodes.Select(node => node.Status)
                .Should().Equal(DagNodeStatus.Failed, DagNodeStatus.DependencyBlocked, DagNodeStatus.DependencyBlocked, DagNodeStatus.Succeeded);
            terminal.Nodes.Select(node => node.OutputAvailable).Should().Equal(false, false, false, true);
            terminal.Nodes[0].Dependencies.Should().BeEmpty();
            terminal.Nodes[1].Dependencies.Select(id => id.Value).Should().Equal("z-subject");
            terminal.Nodes[2].Dependencies.Select(id => id.Value).Should().Equal("a-blocked");
            terminal.Nodes[3].Dependencies.Should().BeEmpty();
            terminal.Nodes.Select(node => node.Failure?.Code).Should()
                .Equal(failureCode, "DEPENDENCY_BLOCKED", "DEPENDENCY_BLOCKED", null);
            (await run.GetOutputAsync(root, token)).Should().BeOfType<DagNodeOutputResult<int>.Unavailable>()
                .Which.Status.Should().Be(DagNodeStatus.Failed);
            (await run.GetOutputAsync(independent, token)).Should().Be(new DagNodeOutputResult<int>.Available(8));
            await AssertNonSuccessHistoryAsync(probe.Inner, terminal, childStatus, token);
        }
        finally { await StopAsync(host); }
    }

    private static async Task AssertNonSuccessHistoryAsync(IWorkflowEventStore store, DagRunSnapshot terminal,
        WorkflowInstanceStatus childStatus, CancellationToken token)
    {
        var child = terminal.Nodes[0].ChildInstanceId!;
        var childHistory = await store.LoadTailAsync(new(child), StreamVersion.Empty, token);
        childHistory.OfType<WorkflowTerminalEvent>().Should().ContainSingle().Which.Status.Should().Be(childStatus);
        if (childStatus == WorkflowInstanceStatus.TimedOut)
            childHistory.OfType<WorkflowWaitRegisteredEvent>().Should().ContainSingle();
        var journal = await store.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(terminal.RunId.Value), StreamVersion.Empty, token);
        var admissionRecords = journal.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted).ToArray();
        var admissions = admissionRecords.Select(record => record.ChangedNodes.Single()).ToArray();
        admissions.Select(node => node.Ordinal).Should().Equal(0, 3);
        var failureJoin = journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.ChildJoined &&
            record.ChangedNodes.Any(node => node.Ordinal == 0)).Subject;
        failureJoin.ChangedNodes.Select(node => node.Ordinal).Should().Equal(0, 1, 2);
        var successJoin = journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.ChildJoined &&
            record.ChangedNodes.Any(node => node.Ordinal == 3)).Subject;
        var closed = journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.Terminal).Subject;
        terminal.CompletedAt.Should().Be(closed.CompletedAt);
        closed.CompletedAt.Should().NotBeNull();
        admissionRecords[1].StreamVersion.Value.Should().BeGreaterThan(failureJoin.StreamVersion.Value);
        closed.StreamVersion.Value.Should().BeGreaterThan(successJoin.StreamVersion.Value);

        foreach (var admission in admissions)
        {
            var node = terminal.Nodes[admission.Ordinal];
            node.ChildInstanceId.Should().Be(admission.ChildInstanceId);
            node.MappedInputFingerprint!.Value.Should().Be(admission.InputWrite!.Fingerprint);
            node.ReadyAt.Should().Be(admission.ReadyAt);
            node.StartedAt.Should().Be(admission.StartedAt);
            node.ReadyAt.Should().NotBeNull();
            node.StartedAt.Should().NotBeNull();
        }
        foreach (var blocked in terminal.Nodes.Skip(1).Take(2))
        {
            blocked.ChildInstanceId.Should().BeNull();
            blocked.MappedInputFingerprint.Should().BeNull();
            blocked.ReadyAt.Should().BeNull();
            blocked.StartedAt.Should().BeNull();
        }
        foreach (var change in failureJoin.ChangedNodes.Concat(successJoin.ChangedNodes))
        {
            terminal.Nodes[change.Ordinal].CompletedAt.Should().Be(change.CompletedAt);
            change.CompletedAt.Should().NotBeNull();
        }
    }

    private sealed class DagOutcomeClock : TimeProvider
    {
        private long offsetTicks;

        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow().AddTicks(Interlocked.Read(ref offsetTicks));

        internal void Advance(TimeSpan duration) => Interlocked.Add(ref offsetTicks, duration.Ticks);
    }
}
