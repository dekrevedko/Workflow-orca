using System.Data.Common;
using System.Transactions;
using OrcaCore.Abstractions.Ids;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;
using static OrcaCore.ProviderCertification.ContractCatalogCertification;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryContractCatalogTests
{
    [Fact]
    public async Task InMemory_SharesOneAtomicCatalogPerProvider()
    {
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        await using var isolated = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var catalog = Resolve(root);
        await AssertAtomicAsync(catalog, catalog, TestContext.Current.CancellationToken);
        var other = Resolve(isolated);
        Assert.NotEqual(catalog.Incarnation, other.Incarnation);
        Assert.Null(other.Read("workflow:one"));
    }

    [Fact]
    public async Task WaitContract_IsPublishedOnlyWithTheWinningAppend()
    {
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        await AssertWaitAppendAsync(root, root, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void DigestCollision_DoesNotAliasTheOriginalKey()
    {
        var key = new WorkflowCatalogKey("name");
        Assert.Throws<InvalidDataException>(() => key.Verify(new WorkflowCatalogKey("Name").Bytes));
    }
}

public static class ContractCatalogCertification
{
    public static async Task AssertRelationalAsync(
        Func<IServiceCollection> services, Func<Task> replaceIncarnation, CancellationToken token)
    {
        await using var first = services().BuildServiceProvider();
        await using var second = services().BuildServiceProvider();
        var a = Resolve(first);
        var b = Resolve(second);
        await AssertAtomicAsync(a, b, token);

        // Prevent ambient transactions from undoing a registration that published a handle.
        using (new TransactionScope(TransactionScopeOption.Required))
        {
            Assert.Null(a.Bind([new("workflow:ambient", "committed")]));
        }
        Assert.Equal("committed", b.Read("workflow:ambient"));

        // Fenced catalog restore. There are no active execution authorities in this fixture.
        var old = a.Incarnation;
        await replaceIncarnation();
        Assert.Throws<InvalidOperationException>(() => a.Read("workflow:one"));
        Assert.Throws<InvalidOperationException>(() => b.Bind([new("workflow:stale", "forbidden")]));
        Assert.Throws<InvalidOperationException>(() => a.Bind([]));
        Assert.Throws<InvalidOperationException>(() => _ = b.Incarnation);

        await using var restored = services().BuildServiceProvider();
        var current = Resolve(restored);
        Assert.NotEqual(old, current.Incarnation);
        Assert.Null(current.Read("workflow:stale"));
        Assert.Equal("committed", current.Read("workflow:ambient"));
        Assert.NotNull(current.Bind([new("workflow:ambient", "replacement")]));
    }

    public static async Task AssertWaitAppendAsync(IServiceProvider first, IServiceProvider second,
        CancellationToken token, Func<bool, Task>? setInsertFailure = null)
    {
        const string key = "event/1/native-fault-event";
        var a = Resolve(first);
        var b = Resolve(second);
        var writer = first.GetRequiredService<IWorkflowEventStore>();
        var contender = second.GetRequiredService<IWorkflowEventStore>();
        var left = ProviderNativeFaultCertification.WorkflowBatch() with { WaitContract = new(key, "left") };
        var right = ProviderNativeFaultCertification.WorkflowBatch() with { WaitContract = new(key, "right") };
        Assert.Null(a.Read(key));
        Assert.Null(b.Read(key));
        Assert.True((await writer.AppendAsync(left with { ExpectedVersion = new(1) }, token)).IsFailure);
        Assert.Null(b.Read(key));

        // The rejected owner path can still commit an authority clock fence.
        var stale = new ExecutionGrant(a.Incarnation, left.StreamId.InstanceId.Value, Guid.NewGuid(), 1, 1, 0, InstanceControl.None);
        Assert.True((await writer.AppendAsync(left with { Owner = stale }, token)).IsFailure);
        Assert.Null(b.Read(key));
        Assert.True((await writer.AppendAsync(left with { WaitContract = new("event/2/native-fault-event", "left") }, token)).IsFailure);
        Assert.Null(b.Read("event/2/native-fault-event"));

        // Raise a native error after the insert, before the append transaction commits.
        if (setInsertFailure is not null)
        {
            await setInsertFailure(true);
            try
            {
                var error = await Assert.ThrowsAnyAsync<DbException>(() => writer.AppendAsync(left, token));
                Assert.Contains("catalog insert fault", error.Message);
            }
            finally { await setInsertFailure(false); }
            Assert.Null(b.Read(key));
            await AssertUnchanged(left);
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Race(IWorkflowEventStore store, ProviderCommitBatch batch)
        {
            await gate.Task.WaitAsync(token);
            return (await store.AppendAsync(batch, token)).IsSuccess;
        }
        var raceA = Race(writer, left);
        var raceB = Race(contender, right);
        gate.SetResult();
        var results = await Task.WhenAll(raceA, raceB);
        Assert.NotEqual(results[0], results[1]);
        var (winner, loser) = results[0] ? (left, right) : (right, left);
        Assert.Equal(winner.WaitContract!.Canonical, a.Read(key));
        Assert.Equal(winner.WaitContract.Canonical, b.Read(key));
        Assert.Equal(winner.Events.Count, (await contender.LoadTailAsync(winner.StreamId, StreamVersion.Empty, token)).Count);
        await AssertUnchanged(loser);
        Assert.True((await writer.AppendAsync(loser with { WaitContract = winner.WaitContract }, token)).IsSuccess);
        Assert.Equal(winner.WaitContract.Canonical, b.Read(key));

        async Task AssertUnchanged(ProviderCommitBatch batch)
        {
            Assert.Empty(await contender.LoadTailAsync(batch.StreamId, StreamVersion.Empty, token));
            Assert.False((await contender.LoadCheckpointAsync(batch.StreamId.InstanceId, token)).HasValue);
        }
    }

    public static string? ReadProbe(IServiceProvider provider) => Resolve(provider).Read("probe");

    internal static IWorkflowContractCatalog Resolve(IServiceProvider provider)
    {
        var catalog = provider.GetRequiredService<IWorkflowContractCatalog>();
        Assert.Same(provider.GetRequiredService<IWorkflowEventStore>(), catalog);
        return catalog;
    }

    internal static async Task AssertAtomicAsync(
        IWorkflowContractCatalog a, IWorkflowContractCatalog b, CancellationToken token)
    {
        // Competing first registrations with opposite caller order and reversible conflict.
        WorkflowCatalogEntry[] left = [new("workflow:one", "left"), new("event:left", "once")];
        WorkflowCatalogEntry[] right = [new("event:right", "twice"), new("workflow:one", "right")];
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<WorkflowCatalogConflict?> Start(IWorkflowContractCatalog host, WorkflowCatalogEntry[] batch)
        {
            await gate.Task.WaitAsync(token);
            return host.Bind(batch);
        }
        var first = Start(a, left);
        var second = Start(b, right);
        gate.SetResult();
        var results = await Task.WhenAll(first, second);
        var winner = results[0] is null ? 0 : 1;
        Assert.Null(results[winner]);
        var expected = winner == 0 ? "left" : "right";
        Assert.Equal(new WorkflowCatalogConflict(1 - winner, expected), results[1 - winner]);
        Assert.Equal(expected, b.Read("workflow:one"));
        Assert.Equal(a.Incarnation, b.Incarnation);
        Assert.NotEqual(Guid.Empty, a.Incarnation);
        Assert.Null(a.Read(winner == 0 ? "event:right" : "event:left"));
        Assert.NotNull(b.Read("event:" + expected));
        Assert.Null(b.Bind([]));

        // Inject a reply loss at the client boundary. The retry must recognize both committed rows.
        WorkflowCatalogEntry[] lost = [new("workflow:lost", "state"), new("event:lost", "wire")];
        void LoseCommittedReply()
        {
            Assert.Null(a.Bind(lost));
            throw new IOException("Lost catalog commit reply.");
        }
        Assert.Throws<IOException>(LoseCommittedReply);
        Assert.Equal("state", b.Read("workflow:lost"));
        Assert.Equal("wire", b.Read("event:lost"));
        Assert.Null(b.Bind(lost));
        Assert.Null(a.Bind([new("event:repeated", "wire"), new("event:repeated", "wire")]));
        Assert.Equal(new WorkflowCatalogConflict(2, "first"),
            b.Bind([new("event:transient", "wire"), new("event:x", "first"), new("event:x", "second")]));
        Assert.Null(a.Read("event:x"));
        Assert.Null(a.Read("event:transient"));

        string[] keys = ["Event", "event", "event ", "event\0", "é", "e\u0301", new string('y', 9000)];
        var canonical = new string('z', 12_000);
        Assert.Null(a.Bind(keys.Select(key => new WorkflowCatalogEntry(key, canonical + key.Length)).ToArray()));
        foreach (var key in keys) Assert.Equal(canonical + key.Length, b.Read(key));
        Assert.Null(b.Read("EVENT"));
        Assert.Equal(new WorkflowCatalogConflict(0, canonical + "Event".Length), a.Bind([new("Event", "changed")]));
        Assert.Equal(canonical + "event".Length, b.Read("event"));
    }
}
