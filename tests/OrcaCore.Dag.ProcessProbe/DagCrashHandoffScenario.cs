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
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;

namespace OrcaCore.Dag.ProcessProbe;

internal static class DagCrashHandoffScenario
{
    private const string ChildStart = "dag-child-start-v1";
    private const string ChildJoin = "dag-child-join-v1";
    private const int Producer = 2;
    private const int Dependent = 3;
    private const int Independent = 4;

    internal static async Task RunAsync(string phase, string provider, string connection, string schema,
        string statePath, CancellationToken token)
    {
        var recovering = phase == "handoff-recover";
        var seed = recovering ? JsonSerializer.Deserialize<Seed>(await File.ReadAllTextAsync(statePath, token))! : null;
        var outputCut = seed?.Output is not null || phase == "handoff-output-cut";
        var producerPlan = Workflow.Durable<int>(DefinitionId.Parse("0564c913-c074-48a8-93c1-8b6b33e14aaa"), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value * 2).Build();
        var pass = Workflow.Durable<int>(DefinitionId.Parse("f1a77279-ec99-495f-b7eb-14c49b26ff89"), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();
        var sourceMappings = 0;
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.Parse("ed640196-db18-4bb9-b663-488117f23c84"), DefinitionVersion.Initial);
        var failed = graph.Node(DagNodeId.Create("failed"), pass.Reference)
            .MapInput(_ => throw new InvalidOperationException("The other branch's input is invalid."));
        graph.Node(DagNodeId.Create("blocked"), pass.Reference).DependsOn(failed).MapInput(input => input.OutputOf(failed));
        var producer = graph.Node(DagNodeId.Create("producer"), producerPlan.Reference).MapInput(input =>
        {
            Interlocked.Increment(ref sourceMappings);
            return input.RunInput + 3;
        });
        var dependent = graph.Node(DagNodeId.Create("dependent"), pass.Reference).DependsOn(producer)
            .MapInput(input => input.RunInput + input.OutputOf(producer));
        var independent = graph.Node(DagNodeId.Create("independent"), pass.Reference).MapInput(input => input.RunInput + 100);
        var plan = graph.Build();

        using var host = Host.CreateDefaultBuilder().ConfigureLogging(log => log.ClearProviders()).ConfigureServices(services =>
        {
            if (provider == "postgres") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
            else services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
            var descriptor = services.Single(service => service.ServiceType == typeof(IWorkflowOutboxStore));
            services.AddSingleton(sp => new CutOutbox((IWorkflowOutboxStore)descriptor.ImplementationFactory!(sp),
                recovering, outputCut, seed?.StartNotice));
            services.AddSingleton<IWorkflowOutboxStore>(sp => sp.GetRequiredService<CutOutbox>());
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("dag-crash-handoff"), Pools = [] }
            }).AddWorkflow(producerPlan).AddWorkflow(pass);
            services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 1 });
        }).Build();
        var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var events = host.Services.GetRequiredService<IWorkflowEventStore>();
        var outbox = host.Services.GetRequiredService<CutOutbox>();
        var workflows = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var projections = host.Services.GetRequiredService<IWorkflowProjectionStore>();

        if (seed is null)
        {
            await host.StartAsync(token);
            var run = (await definition.StartOrGetAsync(7, StartIdempotencyKey.Create("crash-handoff"), token)).GetHandleOrThrow();
            var start = await outbox.ObservedStart.Task.WaitAsync(token);
            start.DagRunOwner.Should().Be(run.RunId.Value);
            start.DispatchAttempt.Should().Be(1);
            var childId = (await run.GetSnapshotAsync(token)).Nodes[Producer].ChildInstanceId!;
            if (outputCut)
            {
                var child = await workflows.GetRequiredHandle(producerPlan.Reference).GetInstanceAsync(childId, token);
                (await child.WaitForOutputAsync(token)).Should().Be(20);
            }
            var evidence = await ReadCutAsync(run, childId, start.OutboxRecordId, outputCut, events, outbox, token);
            await AssertProjectedChildrenAsync(projections, run.RunId, [childId], token);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(evidence), token);
            Console.WriteLine($"DAG_RESTART_CUT phase={phase}");
            await Console.Out.FlushAsync(token);
            // The parent kills the live process with the cut held. The token only bounds a failed test.
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            return;
        }

        Environment.ProcessId.Should().NotBe(seed.ProcessId);
        var reopened = await definition.GetRunAsync(seed.RunId, token);
        var restored = await ReadCutAsync(reopened, seed.ChildId, seed.StartNotice, outputCut, events, outbox, token);
        restored.Version.Should().Be(seed.Version);
        restored.Input.Should().Equal(seed.Input);
        if (seed.Output is { } output) restored.Output.Should().Equal(output);
        await AssertProjectedChildrenAsync(projections, seed.RunId, [seed.ChildId], token);
        await host.StartAsync(token);
        var terminal = await reopened.WaitForTerminalAsync(token);
        terminal.Status.Should().Be(DagRunStatus.Failed);
        terminal.Nodes.Select(node => node.Status).Should().Equal(DagNodeStatus.Failed, DagNodeStatus.DependencyBlocked,
            DagNodeStatus.Succeeded, DagNodeStatus.Succeeded, DagNodeStatus.Succeeded);
        terminal.Nodes[Producer].ChildInstanceId.Should().Be(seed.ChildId);
        Volatile.Read(ref sourceMappings).Should().Be(0, "the admitted producer already has durable mapped bytes");
        if (!outputCut)
            (await outbox.ObservedStart.Task.WaitAsync(token)).DispatchAttempt.Should().Be(2);

        (await reopened.GetOutputAsync(producer, token)).Should().Be(new DagNodeOutputResult<int>.Available(20));
        (await reopened.GetOutputAsync(dependent, token)).Should().Be(new DagNodeOutputResult<int>.Available(27));
        (await reopened.GetOutputAsync(independent, token)).Should().Be(new DagNodeOutputResult<int>.Available(107));
        var journal = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(seed.RunId.Value), StreamVersion.Empty, token);
        var producerJoin = journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.ChildJoined &&
            record.ChangedNodes.Any(node => node.Ordinal == Producer)).Subject;
        var write = producerJoin.ChangedNodes.Single(node => node.Ordinal == Producer).OutputWrite!;
        if (seed.Output is { } committed) write.Bytes.Should().Equal(committed);
        producerJoin.ChangedNodes.Should().ContainSingle(node => node.Ordinal == Dependent && node.State == DagNodeStateV1.Ready);
        var admissions = journal.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
            .Select(record => record.ChangedNodes.Single()).ToArray();
        admissions.Select(node => node.Ordinal).Should().Equal(Producer, Dependent, Independent);
        foreach (var admission in admissions)
        {
            var start = await ReadBoundStartAsync(events, terminal.Nodes[admission.Ordinal].ChildInstanceId!, seed.RunId, token);
            start.InputPayload.Should().Equal(admission.InputWrite!.Bytes);
        }
        admissions[0].InputWrite!.Bytes.Should().Equal(seed.Input);
        JsonSerializer.Deserialize<int>(admissions[1].InputWrite!.Bytes).Should().Be(27);
        await host.StopAsync(token);
        await AssertProjectedChildrenAsync(projections, seed.RunId,
            admissions.Select(admission => terminal.Nodes[admission.Ordinal].ChildInstanceId!).ToArray(), token);
    }

    private static async Task<Seed> ReadCutAsync(DagRunHandle run, InstanceId childId, OutboxRecordId notice, bool outputCut,
        IWorkflowEventStore events, CutOutbox outbox, CancellationToken token)
    {
        var snapshot = await run.GetSnapshotAsync(token);
        snapshot.Status.Should().Be(DagRunStatus.Running);
        snapshot.Nodes.Select(node => node.Status).Should().Equal(DagNodeStatus.Failed, DagNodeStatus.DependencyBlocked,
            DagNodeStatus.Running, DagNodeStatus.Pending, DagNodeStatus.Ready);
        snapshot.Nodes[Producer].ChildInstanceId.Should().Be(childId);
        snapshot.Nodes.Skip(Dependent).Should().OnlyContain(node => node.ChildInstanceId == null && node.MappedInputFingerprint == null);
        snapshot.Nodes[Producer].OutputAvailable.Should().BeFalse();
        var start = await ReadBoundStartAsync(events, childId, run.RunId, token);
        var journal = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId.Value), StreamVersion.Empty, token);
        var admission = journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.InputAdmitted).Subject;
        var input = admission.ChangedNodes.Single().InputWrite!.Bytes;
        start.InputPayload.Should().Equal(input);
        JsonSerializer.Deserialize<int>(input).Should().Be(10);
        journal.Should().NotContain(record => record.Kind == DagRunRecordKindV1.ChildJoined);
        (await outbox.GetStateAsync(notice, token)).Value.Should().Be(outputCut
            ? OutboxRecordState.Dispatched : OutboxRecordState.Claimed);

        var childHistory = await events.LoadTailAsync(new(childId), StreamVersion.Empty, token);
        byte[]? output = null;
        if (outputCut)
        {
            childHistory.OfType<WorkflowCompletedEvent>().Should().ContainSingle();
            var checkpoint = (await events.LoadCheckpointAsync(childId, token)).Value;
            var anchor = InstanceId.Parse(run.RunId.Value.ToString("D"));
            checkpoint.ParentInstanceId.Should().Be(anchor);
            checkpoint.RootInstanceId.Should().Be(anchor);
            checkpoint.Status.Should().Be(WorkflowInstanceStatus.Completed);
            output = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Output!.Payload;
            JsonSerializer.Deserialize<int>(output).Should().Be(20);
        }
        else
        {
            childHistory.Should().ContainSingle("execution has not claimed the committed child continuation");
        }
        return new Seed(Environment.ProcessId, run.RunId, childId, notice, journal[^1].StreamVersion.Value, input, output);
    }

    private static async Task<WorkflowStartedEvent> ReadBoundStartAsync(IWorkflowEventStore events, InstanceId child,
        DagRunId run, CancellationToken token)
    {
        var start = (await events.LoadTailAsync(new(child), StreamVersion.Empty, token))
            .OfType<WorkflowStartedEvent>().Should().ContainSingle().Subject;
        var anchor = InstanceId.Parse(run.Value.ToString("D"));
        start.InstanceId.Should().Be(child);
        start.ParentInstanceId.Should().Be(anchor);
        start.RootInstanceId.Should().Be(anchor);
        return start;
    }

    private static async Task AssertProjectedChildrenAsync(IWorkflowProjectionStore projections, DagRunId run,
        IReadOnlyList<InstanceId> expected, CancellationToken token)
    {
        // The database schema is private to the case. Scan it to catch an extra child
        // stream that is never referenced by the DAG snapshot.
        var instances = await projections.ListLeaseRecoveryCandidatesAsync(token);
        instances.Select(instance => instance.InstanceId).Should().BeEquivalentTo(expected);
        var anchor = InstanceId.Parse(run.Value.ToString("D"));
        instances.Should().OnlyContain(instance => anchor.Equals(instance.RootInstanceId) && anchor.Equals(instance.ParentInstanceId));
    }

    private sealed record Seed(int ProcessId, DagRunId RunId, InstanceId ChildId, OutboxRecordId StartNotice,
        long Version, byte[] Input, byte[]? Output);

    private sealed class CutOutbox(IWorkflowOutboxStore inner, bool recovering, bool outputCut, OutboxRecordId? startNotice)
        : IWorkflowOutboxStore
    {
        private readonly ConcurrentDictionary<OutboxRecordId, OutboxWrite> starts = new();
        internal TaskCompletionSource<OutboxWrite> ObservedStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken token) =>
            throw new InvalidOperationException("The shipped pumps must claim through their lane.");

        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            if (!recovering && request.KindSelector?.Include is { } kinds)
            {
                if (!outputCut && kinds.Contains(OutboxKinds.Continue)) return [];
                if (kinds.Contains(ChildJoin))
                    request = request with { KindSelector = OutboxKindSelector.Including(kinds.Where(kind => kind != ChildJoin).ToArray()) };
                if (!outputCut && kinds.Contains(ChildStart))
                    request = request with { LeaseDuration = TimeSpan.FromSeconds(2) };
            }
            var claimed = await inner.ClaimAsync(request, token);
            foreach (var write in claimed.Where(write => write.Kind == ChildStart && (startNotice is null || write.OutboxRecordId == startNotice)))
                starts[write.OutboxRecordId] = write;
            return claimed;
        }

        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            if (state != OutboxRecordState.Dispatched || !starts.TryGetValue(id, out var start))
                return await inner.MarkAsync(id, attempt, state, token);
            if (!recovering && !outputCut)
            {
                ObservedStart.TrySetResult(start);
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            }
            var marked = await inner.MarkAsync(id, attempt, state, token);
            if (marked) ObservedStart.TrySetResult(start);
            return marked;
        }

        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) =>
            inner.GetDispatchSnapshotAsync(id, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) =>
            inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => inner.ReleaseAsync(id, attempt, token);
    }
}
