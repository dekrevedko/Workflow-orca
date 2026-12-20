using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Durable.Hosting.Dag;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed class DagTurnQueueCertificationTests
{
    [Fact]
    public async Task MixedPurposeLocalQueueIsBoundedCoalescedAndRespectsProviderFifo()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var clock = new Clock(DateTimeOffset.UtcNow);
        await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock.TimeProvider)
            .AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var operations = services.GetRequiredService<IWorkflowOperationalStore>();
        var workflow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(value => value.Value).Build();
        var (run, _) = await DagPumpRunFixture.CreateAsync(store, workflow, false, token);
        var stream = WorkflowStreamId.ForDagRun(run.RunId);
        var beforeTail = await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
        var beforePressure = (await operations.GetOperatorStatisticsAsync(token)).Pressure;
        var probe = new QueueProbe { Inner = store };
        var identity = new DurableDagHostIdentity();
        var local = new DurableDagRunTurns(probe, identity, clock.TimeProvider);
        var sameOwner = new DurableDagRunTurns(probe, identity, clock.TimeProvider);
        var remote = new DurableDagRunTurns(probe, new DurableDagHostIdentity(), clock.TimeProvider);
        var purposes = new[] { DurableDagTurnPurposeV1.Admission, DurableDagTurnPurposeV1.ChildJoin,
            DurableDagTurnPurposeV1.RunCancellation, DurableDagTurnPurposeV1.IntegrityReconciliation };
        var requests = Enumerable.Range(0, 1024)
            .Select(i => new DurableDagTurnRequestV1(run.RunId, Guid.NewGuid(), purposes[i % purposes.Length])).ToArray();
        var first = await local.BeginTurnAsync(requests[0], token);
        Assert.Equal(DurableDagTurnOutcomeV1.Granted, first.Outcome);
        var busyRequest = new DurableDagTurnRequestV1(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.ChildJoin);
        var busy = await sameOwner.BeginTurnAsync(busyRequest, token);
        Assert.Equal(DurableDagTurnOutcomeV1.OwnerBusy, busy.Outcome);
        Assert.Null(busy.Turn);
        Assert.Null(busy.QueueSequence);
        Assert.NotNull(busy.LocalSequence);
        var busyRetry = await sameOwner.BeginTurnAsync(busyRequest, token);
        Assert.Equal(DurableDagTurnOutcomeV1.OwnerBusy, busyRetry.Outcome);
        Assert.Null(busyRetry.Turn);
        Assert.Null(busyRetry.QueueSequence);
        Assert.Equal(busy.LocalSequence, busyRetry.LocalSequence);
        Assert.Equal(3, probe.Acquires);
        Assert.Equal(beforePressure, (await operations.GetOperatorStatisticsAsync(token)).Pressure);
        Assert.Equal(JsonSerializer.Serialize(beforeTail), JsonSerializer.Serialize(await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token)));
        var priorSequence = first.LocalSequence!.Value;
        for (var i = 1; i < requests.Length; i++)
        {
            var queued = await local.BeginTurnAsync(requests[i], token);
            Assert.Equal(DurableDagTurnOutcomeV1.Queued, queued.Outcome);
            Assert.Null(queued.QueueSequence);
            Assert.True(queued.LocalSequence > priorSequence);
            priorSequence = queued.LocalSequence!.Value;
        }
        Assert.Equal(3, probe.Acquires);
        var duplicate = await local.BeginTurnAsync(requests[20], token);
        Assert.Equal(DurableDagTurnOutcomeV1.Queued, duplicate.Outcome);
        Assert.Equal(first.LocalSequence!.Value + 20, duplicate.LocalSequence);
        Assert.Equal(3, probe.Acquires);
        var extra = new DurableDagTurnRequestV1(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.ChildJoin);
        Assert.Equal(DurableDagTurnOutcomeV1.LocalQueueFull, (await local.BeginTurnAsync(extra, token)).Outcome);
        Assert.Equal(3, probe.Acquires);
        Assert.Equal(beforePressure, (await operations.GetOperatorStatisticsAsync(token)).Pressure);
        Assert.Equal(JsonSerializer.Serialize(beforeTail), JsonSerializer.Serialize(await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token)));

        // Cancellation of a queued caller is completed by abandoning its existing request.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => local.BeginTurnAsync(requests[500], cancelled.Token).AsTask());
        await local.AbandonTurnRequestAsync(requests[500], token);
        var replacement = await local.BeginTurnAsync(extra, token);
        Assert.Equal(DurableDagTurnOutcomeV1.Queued, replacement.Outcome);
        Assert.True(replacement.LocalSequence > priorSequence);
        Assert.Equal(3, probe.Acquires);

        // The remote host submits while the first local request holds the real lease.
        // The second local request remains in the boot-local queue until it becomes head.
        var remoteRequest = new DurableDagTurnRequestV1(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.ChildJoin);
        var remoteWaiting = await remote.BeginTurnAsync(remoteRequest, token);
        Assert.Equal(DurableDagTurnOutcomeV1.Queued, remoteWaiting.Outcome);
        Assert.NotNull(remoteWaiting.QueueSequence);
        await local.EndTurnAsync(first.Turn!, token);
        var next = await local.BeginTurnAsync(requests[1], token);
        Assert.Equal(DurableDagTurnOutcomeV1.Queued, next.Outcome);
        Assert.True(next.QueueSequence > remoteWaiting.QueueSequence);
        var remoteGranted = await remote.BeginTurnAsync(remoteRequest, token);
        Assert.Equal(DurableDagTurnOutcomeV1.Granted, remoteGranted.Outcome);
        Assert.Equal(remoteWaiting.QueueSequence, remoteGranted.QueueSequence);
        await remote.EndTurnAsync(remoteGranted.Turn!, token);

        var second = await local.BeginTurnAsync(requests[1], token);
        Assert.Equal(DurableDagTurnOutcomeV1.Granted, second.Outcome);
        Assert.Equal(requests[1].RequestId, second.Turn!.Fence.RequestId);
        await local.EndTurnAsync(second.Turn, token);
        var recovered = await sameOwner.BeginTurnAsync(busyRequest, token);
        Assert.Equal(DurableDagTurnOutcomeV1.Granted, recovered.Outcome);
        Assert.Equal(busy.LocalSequence, recovered.LocalSequence);
        Assert.NotNull(recovered.QueueSequence);
        Assert.Equal(busyRequest.RequestId, recovered.Turn!.Fence.RequestId);
        Assert.Equal(identity.HostId, recovered.Turn.Fence.OwnerId);
        Assert.True(recovered.Turn.Fence.Token > second.Turn.Fence.Token);
        await sameOwner.EndTurnAsync(recovered.Turn, token);

        // Every remaining local entry is granted in original order, except the
        // abandoned caller; the replacement remains at the tail.
        foreach (var request in requests.Skip(2).Where(request => request.RequestId != requests[500].RequestId).Append(extra))
        {
            var granted = await local.BeginTurnAsync(request, token);
            Assert.Equal(DurableDagTurnOutcomeV1.Granted, granted.Outcome);
            Assert.Equal(request.RequestId, granted.Turn!.Fence.RequestId);
            await local.EndTurnAsync(granted.Turn, token);
        }
        Assert.Equal(JsonSerializer.Serialize(beforeTail), JsonSerializer.Serialize(await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token)));
        Assert.Equal(beforePressure, (await operations.GetOperatorStatisticsAsync(token)).Pressure);
    }

    [Fact]
    public async Task CapturedChildBridgeCannotBorrowANewerTurnOrItsLimit()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var workflow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(value => value.Value).Build();
        var registrations = new ServiceCollection();
        registrations.AddOrcaCoreInMemoryDurableProvider();
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions { PartitionId = ResourceGovernancePartitionId.Create("captured-child-turn"), Pools = [] }
        }).AddWorkflow(workflow);
        await using var services = registrations.BuildServiceProvider();
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var bridge = services.GetRequiredService<DurableDagRunBridge>();
        var (run, _) = await DagPumpRunFixture.CreateAsync(store, workflow, false, token, branches: true);
        Assert.Equal(DagNodeStateV1.StartAuthorized, run.Nodes[0].State);
        Assert.Equal(DagNodeStateV1.Ready, run.Nodes[2].State);
        Assert.Equal(run.Graph.RunInputContractKey, bridge.InstallRunInput(run.Graph.Definition, typeof(int)));
        var binding = new DurableDagWorkflowBindingV1(workflow.DefinitionId, workflow.DefinitionVersion,
            ProviderCertification.DagRunCertification.ChildFingerprint(workflow), typeof(int), typeof(int));
        var node = new DurableDagNodeContractV1(new(run.RunId, 2), binding, []);
        var input = new DurableDagMappedInputV1(42, typeof(int));
        var receipt = await bridge.PrepareMappingAsync(node, input, false, token);
        var stream = WorkflowStreamId.ForDagRun(run.RunId);
        var before = await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
        var firstRequest = new DurableDagTurnRequestV1(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.Admission);
        var first = await bridge.BeginTurnAsync(firstRequest, token);
        Assert.Equal(DurableDagTurnOutcomeV1.Granted, first.Outcome);
        var oldTurn = first.Turn!;
        var oldBridge = bridge.OpenChildBridgeForTurn(oldTurn, receipt, 1);
        Assert.IsType<DurableDagInputCommitResultV1.CapacityDeferred>(
            await oldBridge.CommitMappedInputAsync(node, input, token));
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token)));
        await bridge.EndTurnAsync(oldTurn, token);

        var secondRequest = new DurableDagTurnRequestV1(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.Admission);
        var second = await bridge.BeginTurnAsync(secondRequest, token);
        Assert.Equal(DurableDagTurnOutcomeV1.Granted, second.Outcome);
        var newTurn = second.Turn!;
        try
        {
            Assert.True(newTurn.Fence.Token > oldTurn.Fence.Token);
            await Assert.ThrowsAsync<WorkflowConcurrencyException>(() => oldBridge.CommitMappedInputAsync(node, input, token).AsTask());
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token)));
            var currentBridge = bridge.OpenChildBridgeForTurn(newTurn, receipt, 2);
            var committed = Assert.IsType<DurableDagInputCommitResultV1.Committed>(
                await currentBridge.CommitMappedInputAsync(node, input, token));
            Assert.False(committed.WasExisting);
            var after = await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Equal(before.Count + 1, after.Count);
            var admission = Assert.Single(after.Skip(before.Count));
            Assert.Equal(DagRunRecordKindV1.InputAdmitted, admission.Kind);
            var changed = Assert.Single(admission.ChangedNodes);
            Assert.Equal(2, changed.Ordinal);
            Assert.Equal("42"u8.ToArray(), changed.InputWrite!.Bytes);
            Assert.Equal(committed.Receipt.ChildInstanceId, changed.ChildInstanceId);
        }
        finally { await bridge.EndTurnAsync(newTurn, token); }
    }

    // Reimplements only the acquire port; the other calls are forwarded by the existing probe.
    private sealed class QueueProbe : DagEventStoreProbe, IWorkflowEventStore
    {
        internal int Acquires { get; private set; }
        Task<DagRunLeaseResultV1> IWorkflowEventStore.AcquireDagRunLeaseAsync(DagRunLeaseRequestV1 request, CancellationToken token)
        {
            Acquires++;
            return Inner.AcquireDagRunLeaseAsync(request, token);
        }
    }
}
