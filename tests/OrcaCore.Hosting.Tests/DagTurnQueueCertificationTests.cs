using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Durable.Hosting.Dag;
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
        var local = new DurableDagRunTurns(probe, new DurableDagHostIdentity(), clock.TimeProvider);
        var remote = new DurableDagRunTurns(probe, new DurableDagHostIdentity(), clock.TimeProvider);
        var purposes = new[] { DurableDagTurnPurposeV1.Admission, DurableDagTurnPurposeV1.ChildJoin,
            DurableDagTurnPurposeV1.RunCancellation, DurableDagTurnPurposeV1.IntegrityReconciliation };
        var requests = Enumerable.Range(0, 1024)
            .Select(i => new DurableDagTurnRequestV1(run.RunId, Guid.NewGuid(), purposes[i % purposes.Length])).ToArray();
        var first = await local.BeginTurnAsync(requests[0], token);
        Assert.Equal(DurableDagTurnOutcomeV1.Granted, first.Outcome);
        var priorSequence = first.LocalSequence!.Value;
        for (var i = 1; i < requests.Length; i++)
        {
            var queued = await local.BeginTurnAsync(requests[i], token);
            Assert.Equal(DurableDagTurnOutcomeV1.Queued, queued.Outcome);
            Assert.Null(queued.QueueSequence);
            Assert.True(queued.LocalSequence > priorSequence);
            priorSequence = queued.LocalSequence!.Value;
        }
        Assert.Equal(1, probe.Acquires);
        var duplicate = await local.BeginTurnAsync(requests[20], token);
        Assert.Equal(DurableDagTurnOutcomeV1.Queued, duplicate.Outcome);
        Assert.Equal(first.LocalSequence!.Value + 20, duplicate.LocalSequence);
        Assert.Equal(1, probe.Acquires);
        var extra = new DurableDagTurnRequestV1(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.ChildJoin);
        Assert.Equal(DurableDagTurnOutcomeV1.LocalQueueFull, (await local.BeginTurnAsync(extra, token)).Outcome);
        Assert.Equal(1, probe.Acquires);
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
        Assert.Equal(1, probe.Acquires);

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

        // Every remaining local entry is granted in original order, except the
        // abandoned caller; the replacement remains at the tail.
        foreach (var request in requests.Skip(1).Where((_, index) => index != 499).Append(extra))
        {
            var granted = await local.BeginTurnAsync(request, token);
            Assert.Equal(DurableDagTurnOutcomeV1.Granted, granted.Outcome);
            Assert.Equal(request.RequestId, granted.Turn!.Fence.RequestId);
            await local.EndTurnAsync(granted.Turn, token);
        }
        Assert.Equal(JsonSerializer.Serialize(beforeTail), JsonSerializer.Serialize(await store.LoadDagRunTailAsync(stream, StreamVersion.Empty, token)));
        Assert.Equal(beforePressure, (await operations.GetOperatorStatisticsAsync(token)).Pressure);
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
