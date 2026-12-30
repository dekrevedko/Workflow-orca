using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public abstract partial class OutboxTargetCertification
{
    [Theory]
    [MemberData(nameof(FencedTargets))]
    public async Task ReplacementHostSeesTheSameAttempt(string shape, int target)
    {
        var row = await ClaimedAsync(shape);
        // The caller loses this reply. A replacement host cannot tell which target was sent.
        await MarkAsync(row, target);
        var retained = await store.EvidenceAsync(Token);
        await using var reopened = store.Open();
        var outbox = reopened.GetRequiredService<IWorkflowOutboxStore>();
        await ((IWorkflowContractCatalog)outbox).InitializeAsync(Token);
        Assert.Equal(retained, await store.EvidenceAsync(Token));
        Assert.Equal(target == 1 ? "Dispatched" : "Claimed", (await outbox.GetStateAsync(row.OutboxRecordId, Token)).Value.ToString());

        // Repeating either request is safe: an unspent attempt settles once and a spent one never does.
        foreach (var refused in new[] { 0, 2, 999 })
            Assert.False(await outbox.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, (OutboxRecordState)refused, Token));
        Assert.Equal(retained, await store.EvidenceAsync(Token));
        Assert.Equal(target != 1, await outbox.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, OutboxRecordState.Dispatched, Token));
        Assert.Equal("Dispatched", await StateAsync(row));
        await AssertSpentAsync(row);
        Assert.Null(await NextAsync(row));
        Assert.Empty(await EpisodesAsync(row));
    }

    [Fact]
    public async Task LostRetryReplyChargesTheFailureLimitOnce()
    {
        var row = await ClaimedAsync("entered", limit: 1);
        await MarkAsync(row, 3);
        await using var reopened = store.Open();
        var outbox = reopened.GetRequiredService<IWorkflowOutboxStore>();
        await ((IWorkflowContractCatalog)outbox).InitializeAsync(Token);
        Assert.Equal("Poisoned", (await outbox.GetStateAsync(row.OutboxRecordId, Token)).Value.ToString());
        foreach (var target in new[] { 3, 4, 1, 999 })
            Assert.False(await outbox.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, (OutboxRecordState)target, Token));
        Assert.Equal(1, Assert.Single(await EpisodesAsync(row)).Failures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedMarkDoesNotWakeTheNextContinuation(bool grouped)
    {
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        // One execution key per case keeps earlier rows in the shared store out of this selection.
        var execution = $"run-{Guid.NewGuid():N}";
        OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, [1]) { WorkerInstanceId = id.Value };
        Assert.True((await Events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty, OutboxRecords = [Wake(), Wake()],
            Activation = new("test", execution, [])
        }, Token)).IsSuccess);
        var request = new OutboxClaimRequest(1, DateTimeOffset.UtcNow, Lease)
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
            Capabilities = new(((IWorkflowContractCatalog)Events).Incarnation, new HashSet<string> { "test" },
                new HashSet<string> { execution }, None, None),
            Grouping = grouped ? new(1, 0, 1) : null
        };
        var first = Assert.Single(await Outbox.ClaimAsync(request, Token));
        var before = await store.EvidenceAsync(Token);
        foreach (var target in new[] { 0, 2, 999 })
        {
            Assert.False(await MarkAsync(first, target));
            Assert.Empty(await Outbox.ClaimAsync(request, Token));
        }
        Assert.Equal(before, await store.EvidenceAsync(Token));

        Assert.True(await MarkAsync(first, 1));
        var second = Assert.Single(await Outbox.ClaimAsync(request, Token));
        Assert.NotEqual(first.OutboxRecordId, second.OutboxRecordId);
        Assert.Equal(1, second.DispatchAttempt);
        Assert.False(await MarkAsync(first, 1));
        Assert.True(await MarkAsync(second, 1));
        Assert.Empty(await Outbox.ClaimAsync(request, Token));
    }

    [Fact]
    public Task RefusedMarkKeepsAnAddressedDagWake() => DagRunCertification.RefusedMarksKeepAddressedWakeAsync(Events, Token);
}

/// <summary>A database store whose rows can be locked by an unrelated session.</summary>
public abstract class DatabaseOutboxTargetStore : OutboxTargetStore
{
    /// <summary>
    /// The retained values alone. Repeating a mark on a retired attempt may store the same cleared lease again.
    /// </summary>
    public virtual Task<string> ValuesAsync(CancellationToken token) => EvidenceAsync(token);

    /// <summary>The native database clock, never the provider's test clock.</summary>
    public abstract Task<DateTimeOffset> NowAsync(CancellationToken token);

    /// <summary>Holds the stored row until disposal.</summary>
    public abstract Task<OutboxRowLock> LockAsync(Guid outboxRecordId, CancellationToken token);
}

public abstract class OutboxRowLock : IAsyncDisposable
{
    /// <summary>Whether another session currently waits for this lock.</summary>
    public abstract Task<bool> HasWaiterAsync(CancellationToken token);

    public abstract ValueTask DisposeAsync();
}

public abstract class DatabaseOutboxTargetCertification(DatabaseOutboxTargetStore store) : OutboxTargetCertification(store)
{
    private static async Task UntilAsync(Func<Task<bool>> condition, Task<bool> settlement, string failure)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            Assert.False(settlement.IsCompleted, failure);
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, limit.Token);
        }
    }

    public static TheoryData<string, int> LockedTargets()
    {
        var cases = new TheoryData<string, int>();
        foreach (var shape in new[] { "custom", "continuation", "untyped", "entered" })
            foreach (var target in new[] { 1, 999 }) cases.Add(shape, target);
        return cases;
    }

    [Theory]
    [MemberData(nameof(LockedTargets))]
    public async Task DatabaseClockRetiresAnAttemptThatExpiresWhileBlocked(string shape, int target)
    {
        var token = TestContext.Current.CancellationToken;
        var lease = TimeSpan.FromSeconds(6);
        Assert.Null(Clock.TestUtcNow);
        var claimedAfter = await store.NowAsync(token);
        var row = await ClaimedAsync(shape, lease);
        var claimedBefore = await store.NowAsync(token);
        // Hold the row for about four seconds however long the claim took. The SQL Server provider abandons a
        // lock wait after five.
        while (await store.NowAsync(token) < claimedBefore + lease - TimeSpan.FromSeconds(4))
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, token);
        Task<bool> settlement;
        await using (var gate = await store.LockAsync(row.OutboxRecordId.Value, token))
        {
            settlement = Task.Run(() => MarkAsync(row, target), token);
            await UntilAsync(() => gate.HasWaiterAsync(token), settlement, "The settlement never waited for the row.");
            Assert.True(await store.NowAsync(token) < claimedAfter + lease, "The attempt expired before it was blocked.");
            await UntilAsync(async () => await store.NowAsync(token) > claimedBefore + lease, settlement,
                "The settlement finished without the row.");
            Assert.True(await gate.HasWaiterAsync(token));
        }
        Assert.False(await settlement);

        // The retirement is committed. Only now may the provider clock move back into the original lease.
        try
        {
            Clock.TestUtcNow = () => claimedAfter.AddSeconds(1);
            var retired = await store.ValuesAsync(token);
            foreach (var requested in new[] { 1, 3, 4, 0, 999 }) Assert.False(await MarkAsync(row, requested));
            Assert.False(await ReleaseAsync(row));
            Assert.Equal(retired, await store.ValuesAsync(token));
            var next = Assert.IsType<OutboxWrite>(await NextAsync(row));
            Assert.Equal(2, next.DispatchAttempt);
            Assert.False(await MarkAsync(row, target));
            if (shape == "entered") Assert.True(await EnterAsync(next));
            Assert.True(await MarkAsync(next, 1));
            Assert.Empty(await EpisodesAsync(row));
        }
        finally { Clock.TestUtcNow = null; }
    }

    [Theory]
    [MemberData(nameof(LockedTargets))]
    public async Task LiveAttemptKeepsItsRuleAfterWaiting(string shape, int target)
    {
        var token = TestContext.Current.CancellationToken;
        var row = await ClaimedAsync(shape);
        var before = await store.EvidenceAsync(token);
        Task<bool> settlement;
        await using (var gate = await store.LockAsync(row.OutboxRecordId.Value, token))
        {
            settlement = Task.Run(() => MarkAsync(row, target), token);
            await UntilAsync(() => gate.HasWaiterAsync(token), settlement, "The settlement never waited for the row.");
        }
        Assert.Equal(target == 1, await settlement);
        if (target != 1)
        {
            Assert.Equal(before, await store.EvidenceAsync(token));
            Assert.True(await MarkAsync(row, 1));
        }
        Assert.Equal("Dispatched", await StateAsync(row));
        await AssertSpentAsync(row);
    }
}
