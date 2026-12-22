using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

// Drive the same authority and catalog ports as the engine under provider-native barriers.
public static class StorageReservationProbe
{
    public static void AssertClaimedStream(OutboxWrite row, Guid stream) => Assert.Equal(stream, row.ClaimedStreamId);

    public static Task InitializeAsync(IWorkflowEventStore store, CancellationToken token) =>
        Assert.IsAssignableFrom<IWorkflowContractCatalog>(store).InitializeAsync(token);

    public static Task<bool> TakeAsync(IWorkflowEventStore store, Guid instance, CancellationToken token) =>
        Assert.IsAssignableFrom<IInstanceAuthorityStore>(store).UpdateAuthorityAsync(instance,
            (row, now) => row.Take(Guid.NewGuid(), "test", now, InstanceControl.None) is not null, token).AsTask();

    public static async Task VerifyBlockedStoreAsync(IWorkflowEventStore store, Func<Task> damage, CancellationToken token)
    {
        var catalog = Assert.IsAssignableFrom<IWorkflowContractCatalog>(store);
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        Assert.Null(catalog.Bind([new("old", "a")]));
        var id = Guid.NewGuid();
        Assert.True(await TakeAsync(store, id, token));
        await damage();

        Assert.Throws<InvalidOperationException>(() => catalog.Read("old"));
        Assert.Throws<InvalidOperationException>(() => catalog.Bind([new("new", "b")]));
        Assert.Throws<InvalidOperationException>(() => catalog.Bind([]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.UtcNowAsync(token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => authority.DiscoverExpiredAsync(1, token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => TakeAsync(store, id, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => TakeAsync(store, Guid.NewGuid(), token));
    }

    public static async Task VerifyWaitAsync(IWorkflowEventStore writer, IWorkflowEventStore peer,
        bool installed, bool same, bool bind, CancellationToken token,
        Func<Func<Task<bool>>, Func<Task<bool>>, Task<(bool First, bool Second, bool Blocked)>> overlap)
    {
        var catalog = Assert.IsAssignableFrom<IWorkflowContractCatalog>(writer);
        var other = Assert.IsAssignableFrom<IWorkflowContractCatalog>(peer);
        Assert.Equal(catalog.Incarnation, other.Incarnation);
        var name = Guid.NewGuid().ToString("N");
        var next = same ? name : name + "-other";
        var left = Wait(name, "A");
        var right = Wait(next, "B");
        if (installed)
        {
            Assert.Null(catalog.Bind([left.WaitContract!]));
            if (!same) Assert.Null(other.Bind([right.WaitContract!]));
        }

        var (first, second, blocked) = await overlap(
            async () => (await writer.AppendAsync(left, token)).IsSuccess,
            bind ? () => Task.Run(() => other.Bind([right.WaitContract!]) is null, token)
                : async () => (await peer.AppendAsync(right, token)).IsSuccess);
        Assert.True(first);
        Assert.Equal(!same, second);
        Assert.Equal("A", other.Read(left.WaitContract!.Key));
        Assert.Equal(same ? "A" : "B", catalog.Read(right.WaitContract!.Key));
        if (!bind && same)
            Assert.Empty(await writer.LoadTailAsync(right.StreamId, StreamVersion.Empty, token));
        Assert.Equal(same, blocked);

        static ProviderCommitBatch Wait(string name, string canonical)
        {
            var batch = ProviderNativeFaultCertification.WorkflowBatch();
            var registered = batch.Events.OfType<WorkflowWaitRegisteredEvent>().Single();
            return new()
            {
                StreamId = batch.StreamId, ExpectedVersion = StreamVersion.Empty,
                Events = [batch.Events[0], registered with { EventName = name, TimeoutTimerId = null }],
                WaitContract = new("event/1/" + name, canonical)
            };
        }
    }
}
