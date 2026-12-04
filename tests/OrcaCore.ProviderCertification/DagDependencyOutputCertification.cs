using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Hosting.Tests;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    private static int dependencyDecodeGate;
    private static int dependencyDecodeHits;

    public sealed class DependencyDecodePayload
    {
        [JsonConstructor]
        public DependencyDecodePayload(int value)
        {
            if (value == 17 && Volatile.Read(ref dependencyDecodeGate) != 0)
            {
                Interlocked.Increment(ref dependencyDecodeHits);
                throw new InvalidOperationException("The recorded sentinel cannot be reconstructed on this host.");
            }
            Value = value;
        }

        public int Value { get; }
    }

    public static async Task EagerlyDecodesUnusedDependencyAndPreservesNullAsync(Func<IServiceCollection> provider, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        token = timeout.Token;
        Volatile.Write(ref dependencyDecodeGate, 0);
        Volatile.Write(ref dependencyDecodeHits, 0);
        var nullMapperCalls = 0;
        var nullInitCalls = 0;
        var badMapperCalls = 0;
        var rootChild = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value == 0 ? null! : new DependencyDecodePayload(17)).Build();
        var sink = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<DependencyDecodePayload?>(value =>
            {
                if (value is null) Interlocked.Increment(ref nullInitCalls);
                return 42;
            }).End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var goodRoot = graph.Node(DagNodeId.Create("present-null"), rootChild.Reference).MapInput(_ => 0);
        var badRoot = graph.Node(DagNodeId.Create("unreadable"), rootChild.Reference).MapInput(_ => 1);
        var good = graph.Node(DagNodeId.Create("null-dependent"), sink.Reference).DependsOn(goodRoot).MapInput(input =>
        {
            Interlocked.Increment(ref nullMapperCalls);
            return input.OutputOf(goodRoot);
        });
        graph.Node(DagNodeId.Create("unused-bad-dependent"), sink.Reference).DependsOn(goodRoot, badRoot).MapInput(input =>
        {
            Interlocked.Increment(ref badMapperCalls);
            return input.OutputOf(goodRoot);
        });
        var plan = graph.Build();
        var admissions = new[] { NewSignal(), NewSignal() };
        var rootRelease = NewSignal();
        var joins = new[] { NewSignal(), NewSignal() };
        var terminalCommitted = NewSignal();
        Guid target = default;
        var seedProbe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records.FirstOrDefault(record => record.Kind == DagRunRecordKindV1.Created) is { } created)
                    target = created.RunId;
                foreach (var record in batch.DagRun?.Records ?? [])
                    if (record.RunId == target && record.Kind == DagRunRecordKindV1.InputAdmitted)
                        foreach (var node in record.ChangedNodes.Where(node => node.Ordinal < 2)) admissions[node.Ordinal].TrySetResult();
            },
            AfterLeaseRelease = fence =>
            {
                if (fence.RunId == target && admissions[1].Task.IsCompleted) rootRelease.TrySetResult();
            }
        };
        void Observe(ProviderCommitBatch batch)
        {
            foreach (var record in batch.DagRun?.Records ?? [])
            {
                if (record.RunId != target) continue;
                if (record.Kind == DagRunRecordKindV1.ChildJoined)
                    foreach (var node in record.ChangedNodes.Where(node => node.Ordinal < 2 && node.State == DagNodeStateV1.Succeeded))
                        joins[node.Ordinal].TrySetResult();
                if (record.Kind == DagRunRecordKindV1.Terminal && record.State == DagRunStateV1.Failed)
                    terminalCommitted.TrySetResult();
            }
        }
        var workerProbe = new LimitProbe { AfterAppend = Observe };
        var readerProbe = new DagEventStoreProbe { AfterAppend = Observe };
        IServiceCollection SchedulerProvider() => provider().AddSingleton<IWorkflowOutboxStore>(new FakeWorkflowEventStore());
        void Install(OrcaCore.Hosting.OrcaCoreDurableEngineBuilder engine) => engine.AddWorkflow(rootChild).AddWorkflow(sink);
        using var seed = FacadeHost(SchedulerProvider(), seedProbe, dagLimit: 2, configureEngine: Install);
        using var worker = FacadeHost(provider(), workerProbe, dagLimit: null, configureEngine: Install);
        workerProbe.Inbox = worker.Services.GetRequiredService<IWorkflowInboxStore>();
        using var reader = FacadeHost(SchedulerProvider(), readerProbe, dagLimit: 2, configureEngine: Install);
        var seedDefinition = seed.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var readerDefinition = reader.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        await seed.StartAsync(token);
        var workerStarted = false;
        var readerStarted = false;
        try
        {
            var started = (await seedDefinition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("dependency-output-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            target = started.RunId.Value;
            await admissions[0].Task.WaitAsync(token);
            await admissions[1].Task.WaitAsync(token);
            await rootRelease.Task.WaitAsync(token);
            var admitted = await FacadeReadAsync(seedProbe.Inner, target, token);
            Assert.Equal(new[] { DagNodeStateV1.StartAuthorized, DagNodeStateV1.StartAuthorized,
                DagNodeStateV1.Pending, DagNodeStateV1.Pending }, admitted.Nodes.Select(node => node.State));
            await StopFacadeHost(seed);
            await worker.StartAsync(token);
            workerStarted = true;
            await joins[0].Task.WaitAsync(token);
            await joins[1].Task.WaitAsync(token);
            var joined = await FacadeReadAsync(workerProbe.Inner, target, token);
            Assert.Equal(new[] { DagNodeStateV1.Succeeded, DagNodeStateV1.Succeeded,
                DagNodeStateV1.Ready, DagNodeStateV1.Ready }, joined.Nodes.Select(node => node.State));
            var presentNull = Assert.IsType<DagRunValueV1>(joined.Nodes[0].Output);
            Assert.True(presentNull.IsPresent);
            Assert.Equal("null"u8.ToArray(), presentNull.Bytes);
            var recorded = Assert.IsType<DagRunValueV1>(joined.Nodes[1].Output);
            Assert.True(recorded.IsPresent);
            Assert.Equal(17, JsonSerializer.Deserialize<DependencyDecodePayload>(recorded.Bytes)!.Value);
            Assert.Equal(0, Volatile.Read(ref dependencyDecodeHits));
            Assert.Equal(joined.Graph.Nodes[0].OutputContractKey, presentNull.ContractKey);
            Assert.Equal(Convert.ToHexString(SHA256.HashData("null"u8)), presentNull.Fingerprint);
            Volatile.Write(ref dependencyDecodeGate, 1);
            await reader.StartAsync(token);
            readerStarted = true;
            var run = await readerDefinition.GetRunAsync(started.RunId, token);
            await terminalCommitted.Task.WaitAsync(token);
            var terminal = await run.WaitForTerminalAsync(token);
            Assert.Equal(DagRunStatus.Failed, terminal.Status);
            Assert.Equal(DagNodeStatus.Succeeded, terminal.Nodes[2].Status);
            Assert.Equal(DagNodeStatus.Failed, terminal.Nodes[3].Status);
            Assert.Equal("DAG_INPUT_MAPPING_INVALID", terminal.Nodes[3].Failure!.Code);
            Assert.Null(terminal.Nodes[3].ChildInstanceId);
            Assert.Null(terminal.Nodes[3].MappedInputFingerprint);
            Assert.Equal(1, Volatile.Read(ref nullMapperCalls));
            Assert.Equal(1, Volatile.Read(ref nullInitCalls));
            Assert.Equal(0, Volatile.Read(ref badMapperCalls));
            Assert.True(Volatile.Read(ref dependencyDecodeHits) > 0);
            Assert.Equal(new DagNodeOutputResult<int>.Available(42), await run.GetOutputAsync(good, token));
            var tail = await workerProbe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(target), StreamVersion.Empty, token);
            var admittedNodes = tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .Select(record => Assert.Single(record.ChangedNodes)).ToArray();
            Assert.Equal(new[] { 0, 1, 2 }, admittedNodes.Select(node => node.Ordinal));
            var mappedNull = Assert.IsType<DagRunValueV1>(admittedNodes[2].InputWrite);
            Assert.True(mappedNull.IsPresent);
            Assert.Equal(joined.Graph.Nodes[2].InputContractKey, mappedNull.ContractKey);
            Assert.Equal("null"u8.ToArray(), mappedNull.Bytes);
            Assert.Equal(presentNull.Fingerprint, mappedNull.Fingerprint);
            var mappingFailure = Assert.Single(tail, record => record.Kind == DagRunRecordKindV1.MappingFailed);
            Assert.Equal(3, Assert.Single(mappingFailure.ChangedNodes).Ordinal);
            var childId = terminal.Nodes[2].ChildInstanceId!;
            var childTail = await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(childId), StreamVersion.Empty, token);
            var start = Assert.Single(childTail.OfType<WorkflowStartedEvent>());
            Assert.Equal("null"u8.ToArray(), start.InputPayload);
        }
        finally
        {
            Volatile.Write(ref dependencyDecodeGate, 0);
            if (readerStarted) await StopFacadeHost(reader);
            if (workerStarted) await StopFacadeHost(worker);
        }
    }
}
