using System.Collections;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-684")]
public sealed class InMemoryContinuationClaimTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidOldTargetCannotHideAReadyPeer(bool grouped)
    {
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var token = TestContext.Current.CancellationToken;
        var first = await WriteAsync(store);
        var peer = await WriteAsync(store);
        ReplaceStoredWrite(store, first with { WorkerInstanceId = peer.WorkerInstanceId });
        var request = Request(store);
        var claim = await store.ClaimAsync(grouped ? request : request with { Grouping = null }, token);
        Assert.Equal(peer.OutboxRecordId, Assert.Single(claim).OutboxRecordId);
        Assert.Equal(OutboxRecordState.Pending, (await store.GetStateAsync(first.OutboxRecordId, token)).Value);
        var backlog = await ((IWorkerBacklog)store).ReadBacklogAsync(request.Capabilities!, 10, token);
        Assert.Contains(backlog, item => !item.Eligible && item.Key == "target-mismatch" && item.Pending == 1);
    }

    [Fact]
    public async Task LegacyStartProofSelectsOnlyItsMatchingExecution()
    {
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var token = TestContext.Current.CancellationToken;
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var fixture = ProviderNativeFaultCertification.WorkflowBatch();
        var start = Assert.IsType<WorkflowStartedEvent>(fixture.Events[0]) with
            { DefinitionFingerprint = "plan", ContractDigest = "contract" };
        var row = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        Assert.True((await ((IWorkflowEventStore)store).AppendAsync(new ProviderCommitBatch
        {
            StreamId = fixture.StreamId, ExpectedVersion = StreamVersion.Empty,
            Events = [start], OutboxRecords = [row]
        }, token)).IsSuccess);
        Assert.Empty(await store.ClaimAsync(Request(store), token));
        var query = GroupedContinuationProbe.Request(root, WorkerActivation.From(start)!.Execution, 1, 1, 2, 2);
        var delivery = Assert.Single(await store.ClaimAsync(query, token));
        Assert.Equal(row.OutboxRecordId, delivery.OutboxRecordId);
        Assert.Null(delivery.WorkerInstanceId);
        Assert.Equal(fixture.StreamId.InstanceId.Value, delivery.ClaimedStreamId);
    }

    [Fact]
    public async Task FailedTurnOrAttemptIncrementLeavesAllRowsUntouched()
    {
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var first = await WriteAsync(store);
        var second = await WriteAsync(store);
        var request = Request(store) with { MaxCount = 2, Grouping = new(2, 0, 1) };
        var token = TestContext.Current.CancellationToken;
        ReplaceStoredWrite(store, second with { DispatchAttempt = int.MaxValue });
        await Assert.ThrowsAsync<OverflowException>(() => store.ClaimAsync(request, token));
        ReplaceStoredWrite(store, second);
        var stored = Stored(store, second);
        var turn = stored.GetType().GetProperty("WorkerTurn")!;
        turn.SetValue(stored, long.MaxValue - 1);
        await Assert.ThrowsAsync<OverflowException>(() => store.ClaimAsync(request, token));
        turn.SetValue(stored, 2L);
        foreach (var item in new[] { first, second })
            Assert.Equal(OutboxRecordState.Pending, (await store.GetStateAsync(item.OutboxRecordId, token)).Value);
        var current = await store.ClaimAsync(request, token);
        Assert.Equal(2, current.Count);
        Assert.All(current, row => Assert.Equal(1, row.DispatchAttempt));
    }

    private static OutboxClaimRequest Request(IWorkflowOutboxStore store) =>
        new(1, default, TimeSpan.FromSeconds(5))
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
            Capabilities = new(((IWorkflowContractCatalog)store).Incarnation,
                new HashSet<string> { "test" }, new HashSet<string> { "run" }, new HashSet<string>(), new HashSet<string>()),
            Grouping = new(1, 0, 1)
        };

    private static async Task<OutboxWrite> WriteAsync(IWorkflowOutboxStore store)
    {
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var write = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]) { WorkerInstanceId = id.Value };
        Assert.True((await ((IWorkflowEventStore)store).AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty, OutboxRecords = [write],
            Activation = new("test", "run", [])
        }, TestContext.Current.CancellationToken)).IsSuccess);
        return write;
    }

    // Construct retained states that a normal append refuses. No concurrent reader is running.
    private static object Stored(IWorkflowOutboxStore store, OutboxWrite row)
    {
        var field = store.GetType().GetField("outbox", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((IDictionary)field.GetValue(store)!)[row.OutboxRecordId]!;
    }

    private static void ReplaceStoredWrite(IWorkflowOutboxStore store, OutboxWrite row)
    {
        var stored = Stored(store, row);
        stored.GetType().GetProperty("Write")!.SetValue(stored, row);
    }
}
