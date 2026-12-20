using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;

namespace OrcaCore.Dag.ProcessProbe;

internal static class DagDiamondScenario
{
    private const int RunInput = 7;
    private const int Setup = 0;
    private const int Sidecar = 1;
    private const int Independent = 2;
    private const int Root = 3;
    private const int Left = 4;
    private const int Right = 5;
    private const int Dependent = 6;
    private const string SetupWait = "diamond-setup";
    private const string SidecarWait = "diamond-sidecar";
    private const string LeftWait = "diamond-left";
    private const string RightWait = "diamond-right";
    private static readonly WorkflowEventContract Release = WorkflowEventContract.Create(
        EventName.Create("dag-diamond-release"), EventContractVersion.Initial);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task RunAsync(string phase, string provider, string connection, string schema,
        string statePath, CancellationToken token)
    {
        var prerequisite = Workflow.Durable<string>(DefinitionId.Parse("75d5c273-1aa4-4536-ae6a-6c762477df81"), DefinitionVersion.Initial)
            .Init<string>(key => key).Wait(Release, state => CorrelationId.Create(state.Value)).End().Build();
        var pass = Workflow.Durable<int>(DefinitionId.Parse("5e7ad111-4fc2-4b63-ac92-052aa5027c9a"), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();
        var branch = Workflow.Durable<BranchInput>(DefinitionId.Parse("7efa1902-4123-47a5-a6c1-97a7bcd08293"), DefinitionVersion.Initial)
            .Init<BranchInput>(value => value).Wait(Release, state => CorrelationId.Create(state.Value.WaitKey))
            .End(state => state.Value.Value * 2).Build();
        var join = Workflow.Durable<JoinInput>(DefinitionId.Parse("167208ff-8630-493a-b92d-6017dba2e257"), DefinitionVersion.Initial)
            .Init<JoinInput>(value => value).End(state => state.Value.Run + state.Value.Left + state.Value.Right).Build();

        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.Parse("76137a85-1af2-4c4e-be05-88d315e59ba9"), DefinitionVersion.Initial);
        DagNodeRef setup = graph.Node(DagNodeId.Create("z-setup"), prerequisite.Reference).MapInput(_ => SetupWait);
        graph.Node(DagNodeId.Create("m-sidecar"), prerequisite.Reference).MapInput(_ => SidecarWait);
        var independent = graph.Node(DagNodeId.Create("b-independent"), pass.Reference).MapInput(input => input.RunInput + 100);
        var root = graph.Node(DagNodeId.Create("a-root"), pass.Reference).DependsOn(setup).MapInput(input => input.RunInput);
        var left = graph.Node(DagNodeId.Create("l-left"), branch.Reference).DependsOn(root)
            .MapInput(input => new BranchInput(input.OutputOf(root) + 2, LeftWait));
        var right = graph.Node(DagNodeId.Create("r-right"), branch.Reference).DependsOn(root)
            .MapInput(input => new BranchInput(input.OutputOf(root) * 3, RightWait));
        var dependent = graph.Node(DagNodeId.Create("c-join"), join.Reference).DependsOn(left, right)
            .MapInput(input => new JoinInput(input.RunInput, input.OutputOf(left), input.OutputOf(right)));
        var plan = graph.Build();

        using var host = Host.CreateDefaultBuilder().ConfigureLogging(log => log.ClearProviders()).ConfigureServices(services =>
        {
            if (provider == "postgres") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
            else services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
            var descriptor = services.Single(service => service.ServiceType == typeof(IWorkflowEventStore));
            services.AddSingleton(service => new DagDiamondEventProbe(
                (IWorkflowEventStore)descriptor.ImplementationFactory!(service), service.GetRequiredService<IWorkflowInboxStore>()));
            services.AddSingleton<IWorkflowEventStore>(service => service.GetRequiredService<DagDiamondEventProbe>());
            services.AddOrcaCoreEventReader(Release);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 3, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("dag-diamond-probe"), Pools = [] }
            }).AddWorkflow(prerequisite).AddWorkflow(pass).AddWorkflow(branch).AddWorkflow(join);
            services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });
        }).Build();
        var registry = host.Services.GetRequiredService<IDagDefinitionRegistry>();
        var definition = registry.Register(plan).GetHandleOrThrow();
        var probe = host.Services.GetRequiredService<DagDiamondEventProbe>();
        var projections = host.Services.GetRequiredService<IWorkflowProjectionStore>();

        if (phase == "diamond-seed")
        {
            await host.StartAsync(token);
            var run = (await definition.StartOrGetAsync(RunInput, StartIdempotencyKey.Create("diamond-run"), token)).GetHandleOrThrow();
            var setupCommit = await probe.WaitRegisteredAsync(SetupWait, token);
            var sidecarCommit = await probe.WaitRegisteredAsync(SidecarWait, token);
            await AssertParkedAsync(projections, setupCommit, token);
            await AssertParkedAsync(projections, sidecarCommit, token);
            AssertFull(await run.GetSnapshotAsync(token), setupCommit.InstanceId, sidecarCommit.InstanceId);
            await host.StopAsync(token);
            var checkpoint = (await probe.Inner.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(run.RunId.Value), token)).Value;
            var seed = new Seed(Environment.ProcessId, run.RunId, checkpoint.StreamVersion.Value, setupCommit, sidecarCommit);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(seed, Json), token);
            return;
        }

        var saved = JsonSerializer.Deserialize<Seed>(await File.ReadAllTextAsync(statePath, token), Json)!;
        Environment.ProcessId.Should().NotBe(saved.ProcessId);
        var reopened = await definition.GetRunAsync(saved.RunId, token);
        AssertFull(await reopened.GetSnapshotAsync(token), saved.Setup.InstanceId, saved.Sidecar.InstanceId);
        await AssertParkedAsync(projections, saved.Setup, token);
        await AssertParkedAsync(projections, saved.Sidecar, token);

        var markerGraph = global::OrcaCore.Dag.Dag.Define<int>(
            DefinitionId.Parse("38f5ee93-d631-4159-8197-0b7efdfb693d"), DefinitionVersion.Initial);
        markerGraph.Node(DagNodeId.Create("marker"), pass.Reference).MapInput(input => input.RunInput);
        var marker = (await registry.Register(markerGraph.Build()).GetHandleOrThrow()
            .StartOrGetAsync(1, StartIdempotencyKey.Create("diamond-discovery-marker"), token)).GetHandleOrThrow();
        var outbox = host.Services.GetRequiredService<IWorkflowOutboxStore>();
        await AcknowledgeInitialDiscoveryHintsAsync(outbox, marker.RunId.Value, token);
        probe.ObserveDiscovery(saved.RunId.Value, saved.Version, marker.RunId.Value);
        await host.StartAsync(token);
        (await marker.WaitForTerminalAsync(token)).Status.Should().Be(DagRunStatus.Succeeded);
        probe.VisitedParkedRun.Should().BeTrue("the cold discovery pass queues the older run before the marker");
        AssertFull(await reopened.GetSnapshotAsync(token), saved.Setup.InstanceId, saved.Sidecar.InstanceId);
        await AssertParkedAsync(projections, saved.Setup, token);
        await AssertParkedAsync(projections, saved.Sidecar, token);

        var ingress = host.Services.GetRequiredService<IWorkflowEventIngress>();
        await ResumeAsync(ingress, saved.Sidecar, token);
        await probe.JoinedAsync(saved.RunId.Value, Independent, token);
        await AssertParkedAsync(projections, saved.Setup, token);
        var afterOneSlot = await reopened.GetSnapshotAsync(token);
        afterOneSlot.Nodes[Setup].Status.Should().Be(DagNodeStatus.Running);
        afterOneSlot.Nodes[Sidecar].Status.Should().Be(DagNodeStatus.Succeeded);
        afterOneSlot.Nodes[Independent].Status.Should().Be(DagNodeStatus.Succeeded);
        afterOneSlot.Nodes[Root].Status.Should().Be(DagNodeStatus.Pending);
        (await reopened.GetOutputAsync(independent, token)).Should().Be(new DagNodeOutputResult<int>.Available(107));

        await ResumeAsync(ingress, saved.Setup, token);
        var leftCommit = await probe.WaitRegisteredAsync(LeftWait, token);
        var rightCommit = await probe.WaitRegisteredAsync(RightWait, token);
        var beforeJoin = await reopened.GetSnapshotAsync(token);
        beforeJoin.Nodes[Left].ChildInstanceId.Should().Be(leftCommit.InstanceId);
        beforeJoin.Nodes[Right].ChildInstanceId.Should().Be(rightCommit.InstanceId);
        beforeJoin.Nodes[Dependent].Status.Should().Be(DagNodeStatus.Pending);
        beforeJoin.Nodes[Dependent].ChildInstanceId.Should().BeNull();

        var completions = probe.SynchronizeCompletionAppends(leftCommit.InstanceId, rightCommit.InstanceId);
        var resumes = Task.WhenAll(ResumeAsync(ingress, leftCommit, token), ResumeAsync(ingress, rightCommit, token));
        try
        {
            // Both shipped workflow drivers must reach their real terminal append before
            // either is allowed to reach the provider. The store may serialize the commits.
            await completions.BothWaiting.WaitAsync(token);
            var overlap = await reopened.GetSnapshotAsync(token);
            overlap.Nodes[Left].Status.Should().Be(DagNodeStatus.Running);
            overlap.Nodes[Right].Status.Should().Be(DagNodeStatus.Running);
            overlap.Nodes[Dependent].Status.Should().Be(DagNodeStatus.Pending);
            overlap.Nodes[Dependent].MappedInputFingerprint.Should().BeNull();
            overlap.Nodes[Dependent].ChildInstanceId.Should().BeNull();
        }
        finally { completions.Release(); }
        await resumes;
        var terminal = await reopened.WaitForTerminalAsync(token);
        terminal.Status.Should().Be(DagRunStatus.Succeeded);
        terminal.Nodes.Select(node => node.NodeId.Value)
            .Should().Equal("z-setup", "m-sidecar", "b-independent", "a-root", "l-left", "r-right", "c-join");
        terminal.Nodes.Select(node => node.AuthoredOrdinal).Should().Equal(Enumerable.Range(0, 7));
        terminal.Nodes.Should().OnlyContain(node => node.Status == DagNodeStatus.Succeeded);
        terminal.Nodes[Setup].OutputAvailable.Should().BeFalse();
        terminal.Nodes[Sidecar].ChildInstanceId.Should().Be(saved.Sidecar.InstanceId);
        terminal.Nodes[Setup].ChildInstanceId.Should().Be(saved.Setup.InstanceId);
        (await reopened.GetOutputAsync(left, token)).Should().Be(new DagNodeOutputResult<int>.Available(18));
        (await reopened.GetOutputAsync(right, token)).Should().Be(new DagNodeOutputResult<int>.Available(42));
        (await reopened.GetOutputAsync(dependent, token)).Should().Be(new DagNodeOutputResult<int>.Available(67));
        await AssertHistoryAsync(probe.Inner, terminal, token);
        await host.StopAsync(token);
    }

    private static void AssertFull(DagRunSnapshot snapshot, InstanceId setup, InstanceId sidecar)
    {
        snapshot.Status.Should().Be(DagRunStatus.Running);
        snapshot.Nodes[Setup].ChildInstanceId.Should().Be(setup);
        snapshot.Nodes[Sidecar].ChildInstanceId.Should().Be(sidecar);
        snapshot.Nodes.Select(node => node.Status).Should().Equal(
            DagNodeStatus.Running, DagNodeStatus.Running, DagNodeStatus.Ready, DagNodeStatus.Pending,
            DagNodeStatus.Pending, DagNodeStatus.Pending, DagNodeStatus.Pending);
        snapshot.Nodes[Independent].ChildInstanceId.Should().BeNull();
        snapshot.Nodes[Independent].MappedInputFingerprint.Should().BeNull();
    }

    private static async Task AssertParkedAsync(IWorkflowProjectionStore projections, ParkedChild parked, CancellationToken token)
    {
        var child = (await projections.GetAsync(parked.InstanceId, token)).Value;
        child.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        var wait = child.ActiveWaits.Should().ContainSingle().Subject;
        wait.WaitId.Should().Be(parked.WaitId);
        wait.CorrelationId.Should().Be(parked.CorrelationId);
        wait.EventName.Should().Be(Release.EventName.Value);
        wait.EventContractVersion.Should().Be(Release.Version.Value);
    }

    private static async Task ResumeAsync(IWorkflowEventIngress ingress, ParkedChild child, CancellationToken token)
    {
        var inbound = WorkflowInboundEvent.Create(Release, EventId.Create($"diamond-release-{child.InstanceId.Value:D}"),
            child.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(child.InstanceId));
        (await ingress.AcceptAsync(inbound, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
    }

    private static async Task AcknowledgeInitialDiscoveryHintsAsync(IWorkflowOutboxStore outbox, Guid marker, CancellationToken token)
    {
        // Neither run can progress via a startup hint. Discovery queues the older
        // parked run ahead of the liveness marker using the real provider index.
        var notices = await outbox.ClaimAsync(new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30))
        {
            KindSelector = OutboxKindSelector.Including("dag-run-ready-v1")
        }, token);
        notices.Should().Contain(notice => notice.DagRunOwner == marker && notice.RecipientHostId == null);
        foreach (var notice in notices)
            (await outbox.MarkAsync(notice.OutboxRecordId, notice.DispatchAttempt, OutboxRecordState.Dispatched, token))
                .Should().BeTrue();
    }

    private static async Task AssertHistoryAsync(IWorkflowEventStore events, DagRunSnapshot terminal, CancellationToken token)
    {
        var journal = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(terminal.RunId.Value), StreamVersion.Empty, token);
        var changes = journal.SelectMany(record => record.ChangedNodes.Select(change => (Record: record, Change: change))).ToArray();
        (DagRunRecordV1 Record, DagRunNodeChangeV1 Change) Single(int ordinal, DagRunRecordKindV1 kind,
            DagNodeStateV1 state) => changes.Should().ContainSingle(row => row.Change.Ordinal == ordinal &&
                row.Record.Kind == kind && row.Change.State == state).Subject;

        var sidecar = Single(Sidecar, DagRunRecordKindV1.ChildJoined, DagNodeStateV1.Succeeded).Record;
        var admitted = Single(Independent, DagRunRecordKindV1.InputAdmitted, DagNodeStateV1.StartAuthorized).Record;
        var independent = Single(Independent, DagRunRecordKindV1.ChildJoined, DagNodeStateV1.Succeeded).Record;
        var setup = Single(Setup, DagRunRecordKindV1.ChildJoined, DagNodeStateV1.Succeeded);
        setup.Change.OutputWrite.Should().BeNull();
        admitted.StreamVersion.Value.Should().BeGreaterThan(sidecar.StreamVersion.Value);
        independent.StreamVersion.Value.Should().BeLessThan(setup.Record.StreamVersion.Value);
        Single(Root, DagRunRecordKindV1.InputAdmitted, DagNodeStateV1.StartAuthorized).Record.StreamVersion.Value
            .Should().BeGreaterThan(setup.Record.StreamVersion.Value);

        var left = Single(Left, DagRunRecordKindV1.ChildJoined, DagNodeStateV1.Succeeded).Record;
        var right = Single(Right, DagRunRecordKindV1.ChildJoined, DagNodeStateV1.Succeeded).Record;
        var ready = Single(Dependent, DagRunRecordKindV1.ChildJoined, DagNodeStateV1.Ready).Record;
        ready.StreamVersion.Value.Should().Be(Math.Max(left.StreamVersion.Value, right.StreamVersion.Value));
        var dependent = Single(Dependent, DagRunRecordKindV1.InputAdmitted, DagNodeStateV1.StartAuthorized);
        dependent.Record.StreamVersion.Value.Should().BeGreaterThan(ready.StreamVersion.Value);
        var committedInput = dependent.Change.InputWrite!.Bytes;
        JsonSerializer.Deserialize<JoinInput>(committedInput, Json).Should().Be(new JoinInput(7, 18, 42));

        foreach (var node in terminal.Nodes)
        {
            var child = node.ChildInstanceId ?? throw new InvalidOperationException($"Missing child for {node.NodeId}.");
            var start = (await events.LoadTailAsync(new(child), StreamVersion.Empty, token)).OfType<WorkflowStartedEvent>()
                .Should().ContainSingle().Subject;
            start.InstanceId.Should().Be(child);
            if (node.AuthoredOrdinal == Dependent)
                start.InputPayload.Should().Equal(committedInput);
        }
    }

    public sealed record BranchInput(int Value, string WaitKey);
    public sealed record JoinInput(int Run, int Left, int Right);
    private sealed record Seed(int ProcessId, DagRunId RunId, long Version, ParkedChild Setup, ParkedChild Sidecar);
}
