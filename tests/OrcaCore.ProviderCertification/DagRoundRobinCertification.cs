using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.Tests;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task VisitsEligibleRunsOncePerWaveAsync(Func<IServiceCollection> provider, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        token = timeout.Token;
        const int count = 3;
        using var passes = new SemaphoreSlim(0);
        var gates = Enumerable.Range(0, count).Select(_ => new ManualResetEventSlim()).ToArray();
        var entered = new TaskCompletionSource[count, count];
        var admitted = new TaskCompletionSource[count, count];
        var admissionReleased = new TaskCompletionSource[count, count];
        var fullRead = new TaskCompletionSource[count, count];
        var parked = new TaskCompletionSource<WorkflowWaitRegisteredEvent>[count, count];
        var joined = new TaskCompletionSource[count, count];
        var joinReleased = new TaskCompletionSource[count, count];
        var admissionVersions = new long[count, count];
        var admissionFences = new DagRunFenceV1?[count, count];
        var joinFences = new DagRunFenceV1?[count, count];
        var calls = new int[count, count];
        var firstReads = Enumerable.Range(0, count).Select(_ => new List<Guid>()).ToArray();
        var readsComplete = Enumerable.Range(0, count).Select(_ => NewSignal()).ToArray();
        var markerEntered = Enumerable.Range(0, count).Select(_ => NewSignal()).ToArray();
        var markerTerminal = Enumerable.Range(0, count).Select(_ => NewSignal()).ToArray();
        for (var wave = 0; wave < count; wave++)
        for (var run = 0; run < count; run++)
        {
            entered[wave, run] = NewSignal(); admitted[wave, run] = NewSignal();
            admissionReleased[wave, run] = NewSignal(); fullRead[wave, run] = NewSignal();
            parked[wave, run] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            joined[wave, run] = NewSignal(); joinReleased[wave, run] = NewSignal();
        }
        var targets = new ConcurrentDictionary<Guid, int>();
        var markers = new ConcurrentDictionary<Guid, int>();
        var sync = new object();
        var traceWave = -1;
        var releaseEvent = WorkflowEventContract.Create(EventName.Create("round-robin-release"), EventContractVersion.Initial);
        var waitingChild = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Wait(releaseEvent, state => CorrelationId.Create($"round-robin-{state.Value}"))
            .End(state => state.Value).Build();
        var immediateChild = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        for (var ordinal = 0; ordinal < count; ordinal++)
        {
            var current = ordinal;
            graph.Node(DagNodeId.Create($"node-{current}"), waitingChild.Reference).MapInput(input =>
            {
                var index = input.RunInput;
                Interlocked.Increment(ref calls[current, index]);
                entered[current, index].TrySetResult();
                gates[current].Wait(token);
                return index * 10 + current;
            });
        }
        var plan = graph.Build();
        var markerGraph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        markerGraph.Node(DagNodeId.Create("marker"), immediateChild.Reference).MapInput(input =>
        {
            markerEntered[input.RunInput].TrySetResult();
            return input.RunInput;
        });
        var markerPlan = markerGraph.Build();
        var schedulerProbe = new RoundRobinDiscoveryProbe
        {
            IsTarget = id => targets.ContainsKey(id),
            BeforeDiscovery = passes.WaitAsync,
            RewriteCheckpoint = checkpoint =>
            {
                if (!targets.TryGetValue(checkpoint.RunId, out var run)) return checkpoint;
                lock (sync)
                {
                    if (traceWave >= 0 && !firstReads[traceWave].Contains(checkpoint.RunId))
                    {
                        firstReads[traceWave].Add(checkpoint.RunId);
                        if (firstReads[traceWave].Count == count) readsComplete[traceWave].TrySetResult();
                    }
                    for (var wave = 0; wave < count; wave++)
                        if (admissionVersions[wave, run] > 0 && checkpoint.StreamVersion.Value >= admissionVersions[wave, run])
                            fullRead[wave, run].TrySetResult();
                }
                return checkpoint;
            },
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records.FirstOrDefault(record => record.Kind == DagRunRecordKindV1.InputAdmitted) is not { } record ||
                    !targets.TryGetValue(record.RunId, out var run)) return;
                var wave = Assert.Single(record.ChangedNodes).Ordinal;
                lock (sync)
                {
                    admissionVersions[wave, run] = record.StreamVersion.Value;
                    admissionFences[wave, run] = batch.DagRun.Fence;
                    admitted[wave, run].TrySetResult();
                }
            },
            AfterLeaseRelease = fence =>
            {
                if (!targets.TryGetValue(fence.RunId, out var run)) return;
                lock (sync)
                    for (var wave = 0; wave < count; wave++)
                        if (admissionFences[wave, run] == fence) admissionReleased[wave, run].TrySetResult();
            }
        };
        var workerProbe = new LimitProbe
        {
            AfterAppend = batch =>
            {
                foreach (var wait in batch.Events.OfType<WorkflowWaitRegisteredEvent>())
                {
                    var prefix = "round-robin-";
                    if (!wait.CorrelationId.Value.StartsWith(prefix, StringComparison.Ordinal) ||
                        !int.TryParse(wait.CorrelationId.Value[prefix.Length..], out var value)) continue;
                    var run = value / 10;
                    var wave = value % 10;
                    if (run < count && wave < count) parked[wave, run].TrySetResult(wait);
                }
                foreach (var record in batch.DagRun?.Records ?? [])
                {
                    if (record.Kind == DagRunRecordKindV1.Terminal && markers.TryGetValue(record.RunId, out var marker))
                        markerTerminal[marker].TrySetResult();
                    if (record.Kind != DagRunRecordKindV1.ChildJoined || !targets.TryGetValue(record.RunId, out var run)) continue;
                    var wave = Assert.Single(record.ChangedNodes, node => node.State == DagNodeStateV1.Succeeded).Ordinal;
                    lock (sync)
                    {
                        joinFences[wave, run] = batch.DagRun!.Fence;
                        joined[wave, run].TrySetResult();
                    }
                }
            },
            AfterLeaseRelease = fence =>
            {
                if (!targets.TryGetValue(fence.RunId, out var run)) return;
                lock (sync)
                    for (var wave = 0; wave < count; wave++)
                        if (joinFences[wave, run] == fence) joinReleased[wave, run].TrySetResult();
            }
        };
        using var worker = FacadeHost(provider().AddOrcaCoreEventReader(releaseEvent), workerProbe, dagLimit: null,
            configureEngine: engine => engine.AddWorkflow(waitingChild).AddWorkflow(immediateChild));
        workerProbe.Inbox = worker.Services.GetRequiredService<IWorkflowInboxStore>();
        await worker.StartAsync(token);
        using var scheduler = FacadeHost(provider().AddSingleton<IWorkflowOutboxStore>(new FakeWorkflowEventStore()),
            schedulerProbe, dagLimit: 1,
            configureEngine: engine => engine.AddWorkflow(waitingChild).AddWorkflow(immediateChild));
        var registry = scheduler.Services.GetRequiredService<IDagDefinitionRegistry>();
        var definition = registry.Register(plan).GetHandleOrThrow();
        var markerDefinition = registry.Register(markerPlan).GetHandleOrThrow();
        var runs = new DagRunHandle[count];
        for (var index = 0; index < count; index++)
        {
            runs[index] = (await definition.StartOrGetAsync(index,
                StartIdempotencyKey.Create("round-robin-" + index + "-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            Assert.True(targets.TryAdd(runs[index].RunId.Value, index));
        }
        await scheduler.StartAsync(token);
        try
        {
            for (var wave = 0; wave < count; wave++)
            {
                lock (sync) traceWave = wave;
                passes.Release();
                var page = await schedulerProbe.Pages.Reader.ReadAsync(token);
                Assert.Equal(runs.Select(run => run.RunId.Value), page.Select(row => row.RunId));
                Assert.True(page.Zip(page.Skip(1), (a, b) => a.CreationSequence < b.CreationSequence).All(value => value));
                await readsComplete[wave].Task.WaitAsync(token);
                for (var run = 0; run < count; run++) await entered[wave, run].Task.WaitAsync(token);
                lock (sync)
                {
                    Assert.Equal(page.Select(row => row.RunId), firstReads[wave]);
                    traceWave = -1;
                }
                for (var run = 0; run < count; run++)
                {
                    Assert.Equal(1, Volatile.Read(ref calls[wave, run]));
                    for (var future = wave + 1; future < count; future++)
                        Assert.Equal(0, Volatile.Read(ref calls[future, run]));
                }
                gates[wave].Set();
                for (var run = 0; run < count; run++)
                {
                    await admitted[wave, run].Task.WaitAsync(token);
                    await admissionReleased[wave, run].Task.WaitAsync(token);
                    await fullRead[wave, run].Task.WaitAsync(token);
                    var wait = await parked[wave, run].Task.WaitAsync(token);
                    var projection = (await worker.Services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(wait.InstanceId, token)).Value;
                    Assert.Equal(WorkflowInstanceStatus.Waiting, projection.Status);
                    Assert.Equal(wait.WaitId, Assert.Single(projection.ActiveWaits).WaitId);
                }
                // A later independent marker is discovered after the three full reads.
                // Its visit fences the single dispatcher before W reopens the slots.
                var marker = (await markerDefinition.StartOrGetAsync(wave,
                    StartIdempotencyKey.Create("round-robin-marker-" + wave + "-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
                Assert.True(markers.TryAdd(marker.RunId.Value, wave));
                passes.Release();
                var markerPage = await schedulerProbe.Pages.Reader.ReadAsync(token);
                Assert.Equal(runs.Select(run => run.RunId.Value).Append(marker.RunId.Value), markerPage.Select(row => row.RunId));
                await markerEntered[wave].Task.WaitAsync(token);
                await markerTerminal[wave].Task.WaitAsync(token);
                Assert.Equal(DagRunStatus.Succeeded, (await marker.WaitForTerminalAsync(token)).Status);
                for (var run = 0; run < count; run++)
                {
                    for (var future = wave + 1; future < count; future++)
                        Assert.Equal(0, Volatile.Read(ref calls[future, run]));
                    Assert.Equal(wave + 1, schedulerProbe.UniqueAdmissionRequests(runs[run].RunId.Value));
                }
                for (var run = 0; run < count; run++)
                {
                    var wait = await parked[wave, run].Task.WaitAsync(token);
                    var message = WorkflowInboundEvent.Create(releaseEvent, EventId.Create($"round-robin-{run}-{wave}"),
                        wait.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(wait.InstanceId));
                    Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await worker.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token));
                }
                for (var run = 0; run < count; run++)
                {
                    await joined[wave, run].Task.WaitAsync(token);
                    await joinReleased[wave, run].Task.WaitAsync(token);
                }
            }
            for (var run = 0; run < count; run++)
            {
                Assert.Equal(DagRunStatus.Succeeded, (await runs[run].WaitForTerminalAsync(token)).Status);
                var tail = await workerProbe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(runs[run].RunId.Value), StreamVersion.Empty, token);
                var admissions = tail.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                    .Select(record => Assert.Single(record.ChangedNodes)).ToArray();
                Assert.Equal(new[] { 0, 1, 2 }, admissions.Select(item => item.Ordinal));
                Assert.Equal(3, tail.Count(record => record.Kind == DagRunRecordKindV1.ChildJoined));
                for (var wave = 0; wave < count; wave++)
                {
                    Assert.Equal(1, Volatile.Read(ref calls[wave, run]));
                    var wait = await parked[wave, run].Task.WaitAsync(token);
                    Assert.Equal(wait.InstanceId, admissions[wave].ChildInstanceId);
                    var childTail = await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(wait.InstanceId), StreamVersion.Empty, token);
                    Assert.Single(childTail.OfType<WorkflowStartedEvent>());
                }
            }
        }
        finally
        {
            foreach (var gate in gates) gate.Set();
            await StopFacadeHost(scheduler);
            await StopFacadeHost(worker);
            foreach (var gate in gates) gate.Dispose();
        }
    }

    private sealed class RoundRobinDiscoveryProbe : DagEventStoreProbe, IWorkflowEventStore
    {
        private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, byte>> admissionRequests = new();
        internal Func<Guid, bool> IsTarget { get; init; } = _ => false;
        internal int UniqueAdmissionRequests(Guid run) => admissionRequests.TryGetValue(run, out var requests) ? requests.Count : 0;
        internal Channel<IReadOnlyList<DagRunDiscoveryV1>> Pages { get; } = Channel.CreateUnbounded<IReadOnlyList<DagRunDiscoveryV1>>();
        async Task<DagRunLeaseResultV1> IWorkflowEventStore.AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token)
        {
            var result = await Inner.AcquireDagRunLeaseAsync(request, token);
            if (request.Purpose == DagRunLeasePurposeV1.Admission && IsTarget(request.RunId))
                admissionRequests.GetOrAdd(request.RunId, _ => new()).TryAdd(request.RequestId, 0);
            return result;
        }
        async Task<IReadOnlyList<DagRunDiscoveryV1>> IWorkflowEventStore.ListRecoverableDagRunsAsync(DagRunDiscoveryRequestV1 request, CancellationToken token)
        {
            var page = await base.ListRecoverableDagRunsAsync(request, token);
            Pages.Writer.TryWrite(page);
            return page;
        }
    }
}
