using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class WorkerSelectionTests
{
    [Fact]
    [Trait("AC", "AC-684")]
    public async Task GroupedContinuationClaimsShareTheStoreGate()
    {
        await using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        await GroupedContinuationCertification.VerifyAsync(provider, provider, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-657")]
    public async Task WriterOnlyHost_ClaimsFirstEligibleAfterLongUnsupportedPrefix()
    {
        using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var token = TestContext.Current.CancellationToken;
        var store = provider.GetRequiredService<IWorkflowEventStore>();
        var outbox = provider.GetRequiredService<IWorkflowOutboxStore>();
        var catalog = (IWorkflowContractCatalog)store;
        var backlog = (IWorkerBacklog)store;
        var now = DateTimeOffset.UtcNow;
        var clock = ((IFencedTimerScheduler)store).InstanceAuthorityClock;
        clock.TestUtcNow = () => now;
        var v1 = WorkerCapabilities.WriterKey("invoice", 1, "wire");
        var v2 = WorkerCapabilities.WriterKey("invoice", 2, "wire");
        var empty = new HashSet<string>();
        var older = new WorkerCapabilities(catalog.Incarnation, empty, empty, empty, new HashSet<string> { v1 });
        var newer = older with { Writers = new HashSet<string> { v2 } };
        var records = Enumerable.Range(0, 1025).Select(i =>
            new OutboxWrite(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, [1, 2, 3])
            {
                WorkerEnqueuedAt = now.AddSeconds(i - 1024),
                WorkerWriterKey = i == 1024 ? v1 : v2
            }).ToArray();
        var append = await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(InstanceId.Parse(Guid.NewGuid().ToString())),
            ExpectedVersion = StreamVersion.Empty,
            OutboxRecords = records
        }, token);
        Assert.True(append.IsSuccess);
        var request = new OutboxClaimRequest(1, now, TimeSpan.FromMinutes(1));
        Assert.Empty(await outbox.ClaimAsync(request, token));
        Assert.Empty(await outbox.ClaimAsync(request with { Capabilities = older with { Writers = empty } }, token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await outbox.ClaimAsync(request with { Capabilities = older with { Incarnation = Guid.NewGuid() } }, token));
        var totals = await backlog.ReadBacklogAsync(older, 0, token);
        Assert.Equal(1025, totals.Sum(group => group.Pending));
        Assert.All(totals, group => Assert.Empty(group.Key));
        Assert.Equal(1, totals.Single(group => group.Eligible).Pending);
        var oldest = Assert.Single(await backlog.ReadBacklogAsync(older, 1, token));
        Assert.False(oldest.Eligible);
        Assert.Equal(1024, oldest.Pending);
        Assert.Equal(now.AddSeconds(-1024), oldest.Oldest);
        var selected = Assert.Single(await outbox.ClaimAsync(request with { Capabilities = older }, token));
        Assert.Equal(records[^1].OutboxRecordId, selected.OutboxRecordId);
        Assert.Equal(1, selected.DispatchAttempt);
        Assert.Empty(await outbox.ClaimAsync(request with { Capabilities = older }, token));
        var ready = Assert.Single(await outbox.ClaimAsync(request with { Capabilities = newer }, token));
        Assert.Equal(records[0].OutboxRecordId, ready.OutboxRecordId);
        Assert.Equal(1, ready.DispatchAttempt);
        clock.TestUtcNow = () => now.AddMinutes(2);
        var reclaimed = Assert.Single(await outbox.ClaimAsync(request with
        {
            Capabilities = older,
            ClaimedAt = now.AddMinutes(2)
        }, token));
        Assert.Equal(selected.OutboxRecordId, reclaimed.OutboxRecordId);
        Assert.Equal(2, reclaimed.DispatchAttempt);
        Assert.False(await outbox.ReleaseAsync(selected.OutboxRecordId, selected.DispatchAttempt, token));
        Assert.True(await outbox.MarkAsync(reclaimed.OutboxRecordId, reclaimed.DispatchAttempt, OutboxRecordState.Dispatched, token));
    }

    [Fact]
    [Trait("AC", "AC-658")]
    public async Task ClaimUsesLatestActivationAndAllNominalReaders()
    {
        using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var token = TestContext.Current.CancellationToken;
        var store = provider.GetRequiredService<IWorkflowEventStore>();
        var outbox = provider.GetRequiredService<IWorkflowOutboxStore>();
        var id = InstanceId.Parse(Guid.NewGuid().ToString());
        var start = new WorkerActivation("def-v2", "execution-v2", []);
        var ready = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1])
        {
            WorkerInstanceId = id.Value
        };
        var batch = new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(id), ExpectedVersion = StreamVersion.Empty,
            OutboxRecords = [ready], Activation = start
        };
        Assert.True((await store.AppendAsync(batch, token)).IsSuccess);
        Assert.True((await store.AppendAsync(batch with
        {
            OutboxRecords = [], Activation = start with { Readers = ["approved", "original"] }
        }, token)).IsSuccess);
        var old = new WorkerCapabilities(((IWorkflowContractCatalog)store).Incarnation,
            new HashSet<string> { start.Definition }, new HashSet<string> { start.Execution },
            new HashSet<string> { "approved", "renamed" }, new HashSet<string>());
        var request = new OutboxClaimRequest(1, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        Assert.Empty(await outbox.ClaimAsync(request, token));
        Assert.Empty(await outbox.ClaimAsync(request with { Capabilities = old }, token));
        var correct = old with { Readers = new HashSet<string> { "approved", "original" } };
        var row = Assert.Single(await outbox.ClaimAsync(request with { Capabilities = correct }, token));
        Assert.Equal(1, row.DispatchAttempt);
    }

    [Fact]
    [Trait("AC", "AC-658")]
    public async Task TwoWorkersSkipOtherWakesForAnAlreadyLeasedInstance()
    {
        using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var token = TestContext.Current.CancellationToken;
        var store = provider.GetRequiredService<IWorkflowEventStore>();
        var outbox = provider.GetRequiredService<IWorkflowOutboxStore>();
        var activation = new WorkerActivation("def", "plan", []);
        var grant = new WorkerCapabilities(((IWorkflowContractCatalog)store).Incarnation,
            new HashSet<string> { "def" }, new HashSet<string> { "plan" }, new HashSet<string>(), new HashSet<string>());
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var instance in ids)
        {
            var batch = new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(InstanceId.Parse(instance.ToString())),
                ExpectedVersion = StreamVersion.Empty,
                Activation = activation,
                OutboxRecords = [new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1])]
            };
            // A missing recovery projection must never create a public unrestricted wake.
            Assert.False(WorkflowWriteSet.TargetsOnlyStream(batch));
            Assert.True((await store.AppendAsync(batch with
            {
                OutboxRecords = Enumerable.Range(0, 2).Select(_ => new OutboxWrite(
                    OutboxRecordId.New(), OutboxKinds.Continue, [1]) { WorkerInstanceId = instance }).ToArray()
            }, token)).IsSuccess);
        }
        var request = new OutboxClaimRequest(1, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)) { Capabilities = grant };
        var first = Assert.Single(await outbox.ClaimAsync(request, token));
        var second = Assert.Single(await outbox.ClaimAsync(request, token));
        Assert.NotEqual(first.WorkerInstanceId, second.WorkerInstanceId);
        // A restored database can have identical row IDs and attempt numbers.
        using (new WorkerSettlement(grant with { Incarnation = Guid.NewGuid() }))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                outbox.MarkPoisonedAsync(first.OutboxRecordId, first.DispatchAttempt, "stale", null, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                outbox.ReleaseAsync(first.OutboxRecordId, first.DispatchAttempt, token));
        }
        Assert.Equal(OutboxRecordState.Claimed, (await outbox.GetStateAsync(first.OutboxRecordId, token)).Value);
        Assert.Empty(await outbox.ClaimAsync(request, token));
        Assert.True(await outbox.ReleaseAsync(first.OutboxRecordId, first.DispatchAttempt, token));
        Assert.Single(await outbox.ClaimAsync(request with { MaxCount = 5 }, token));
    }

    [Fact]
    public async Task InMemoryRebuildsMissingActivationFromTheCommittedStart()
    {
        using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        await WorkerSelectionCertification.VerifyRepairAsync(provider, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void RecoverySkipsHistoricalReceiptsAndForeignControl()
    {
        var now = DateTimeOffset.UtcNow;
        var empty = new HashSet<string>();
        var worker = new WorkerCapabilities(Guid.NewGuid(), empty, empty, empty, empty) { Partition = "p" };
        var activation = new WorkerActivation("other", "unsupported", []);
        var row = new InstanceAuthority { Instance = Guid.NewGuid(), Store = worker.Incarnation, Partition = "p" };
        var grant = new ExecutionGrant(row.Store, row.Instance, Guid.NewGuid(), 1, 1, 0, InstanceControl.None);
        var dispatch = new PhysicalDispatch(Guid.NewGuid(), grant, 0, "a", 1, false);
        row.Activity[dispatch.Id] = new ActivityEvidence(dispatch, now, now, true);
        Assert.False(worker.CanRecover(row, activation, now));
        row.Activity[dispatch.Id] = new ActivityEvidence(dispatch, now);
        Assert.True(worker.CanRecover(row, activation, now));
        row.Partition = "p ";
        row.Control = InstanceControl.Cancellation;
        Assert.False(worker.CanRecover(row, activation, now));
    }

    [Fact]
    public async Task BatchOneYieldsBetweenRetryableWriters()
    {
        using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var token = TestContext.Current.CancellationToken;
        var events = provider.GetRequiredService<IWorkflowEventStore>();
        var outbox = provider.GetRequiredService<IWorkflowOutboxStore>();
        var empty = new HashSet<string>();
        var worker = new WorkerCapabilities(((IWorkflowContractCatalog)events).Incarnation,
            empty, empty, empty, new HashSet<string> { "invoice" });
        var records = Enumerable.Range(0, 2).Select(_ => new OutboxWrite(OutboxRecordId.New(),
            OutboxKinds.WorkflowEvent, [1]) { WorkerWriterKey = "invoice" }).ToArray();
        Assert.True((await events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(InstanceId.Parse(Guid.NewGuid().ToString())),
            ExpectedVersion = StreamVersion.Empty, OutboxRecords = records
        }, token)).IsSuccess);
        var request = new OutboxClaimRequest(1, default, TimeSpan.FromMinutes(1)) { Capabilities = worker };
        for (var i = 0; i < 8; i++)
        {
            var row = Assert.Single(await outbox.ClaimAsync(request, token));
            Assert.Equal(records[i % 2].OutboxRecordId, row.OutboxRecordId);
            Assert.Equal(1 + i / 2, row.DispatchAttempt);
            Assert.True(await outbox.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, OutboxRecordState.Retryable, token));
        }

        // Keep admitting a fresh eligible sibling before each turn. A strict
        // fewest-attempts ordering would never visit either original row.
        var revisited = new HashSet<OutboxRecordId>();
        for (var i = 0; i < 8; i++)
        {
            Assert.True((await events.AppendAsync(new ProviderCommitBatch
            {
                StreamId = new WorkflowStreamId(InstanceId.Parse(Guid.NewGuid().ToString())),
                ExpectedVersion = StreamVersion.Empty, OutboxRecords = [records[0] with { OutboxRecordId = OutboxRecordId.New() }]
            }, token)).IsSuccess);
            var row = Assert.Single(await outbox.ClaimAsync(request, token));
            revisited.Add(row.OutboxRecordId);
            Assert.True(await outbox.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, OutboxRecordState.Retryable, token));
        }
        Assert.All(records, row => Assert.Contains(row.OutboxRecordId, revisited));
    }
}
