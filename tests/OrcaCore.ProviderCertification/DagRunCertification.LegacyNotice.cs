using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    private const int Planted = 999;

    // One delivered notice and one waiting notice for the same run, subscription and recipient.
    private static async Task<(WakeRun Run, OutboxWrite Delivered, OutboxWrite Waiting)> NoticeGroupAsync(
        IWorkflowEventStore store, CancellationToken token)
    {
        var outbox = (IWorkflowOutboxStore)store;
        var run = await WakeRun.CreateAsync(store, 4, token);
        await run.AdvanceAsync(token);
        var delivered = await run.ClaimAsync(outbox, DateTimeOffset.UtcNow, 2, token);
        Assert.True(await outbox.MarkAsync(delivered.OutboxRecordId, delivered.DispatchAttempt, OutboxRecordState.Dispatched, token));
        await run.AdvanceAsync(token);
        var waiting = await run.ClaimAsync(outbox, DateTimeOffset.UtcNow, 3, token);
        Assert.True(await outbox.ReleaseAsync(waiting.OutboxRecordId, waiting.DispatchAttempt, token));
        Assert.NotEqual(delivered.OutboxRecordId, waiting.OutboxRecordId);
        return (run, delivered, waiting);
    }

    // The same coordinate can be scanned again only after a full page cycle.
    private static async Task<int> PruneCycleAsync(IWorkflowEventStore store, int page, int candidates, CancellationToken token)
    {
        var removed = 0;
        for (var call = 0; call < 2 * (candidates + 1); call++)
        {
            var count = await store.PruneExpiredDagRunObserversAsync(page, token);
            Assert.InRange(count, 0, page);
            removed += count;
        }
        return removed;
    }

    internal static Task UnknownNoticeKeepsGroupAsync(OutboxTargetStore fixture, int state, bool unsubscribe, CancellationToken token) =>
        UnknownNoticeKeepsGroupAsync(fixture, (id, t) => fixture.PlantAsync(id, state, t), unsubscribe, token);

    public static async Task UnknownNoticeKeepsGroupAsync(OutboxTargetStore fixture, Func<Guid, CancellationToken, Task> plant,
        bool unsubscribe, CancellationToken token)
    {
        var store = fixture.Host.GetRequiredService<IWorkflowEventStore>();
        var outbox = (IWorkflowOutboxStore)store;
        // Either member of the group can be the unclassified one.
        foreach (var plantDelivered in new[] { true, false })
        {
            var (run, delivered, waiting) = await NoticeGroupAsync(store, token);
            var sub = run.Subscription;
            var peer = sub with { SubscriptionId = Guid.NewGuid(), RecipientHostId = Guid.NewGuid(), AfterVersion = run.Head.StreamVersion };
            Assert.Equal(DagRunSubscribeOutcomeV1.Subscribed, (await store.SubscribeDagRunAsync(peer, token)).Outcome);
            var suspect = (plantDelivered ? delivered : waiting).OutboxRecordId.Value;
            await plant(suspect, token);
            var before = await fixture.EvidenceAsync(token);

            if (unsubscribe)
                for (var repeat = 0; repeat < 2; repeat++)
                    await store.UnsubscribeDagRunAsync(sub.SubscriptionId, sub.RecipientHostId, token);
            else
            {
                await store.SubscribeDagRunAsync(sub with { AfterVersion = run.Head.StreamVersion, LeaseDuration = TimeSpan.FromMilliseconds(1) }, token);
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
            }
            Assert.Equal(0, await PruneCycleAsync(store, 1000, 1, token));
            Assert.Equal(before, await fixture.EvidenceAsync(token));

            // The run still progresses and notifies its live peer. The former recipient gets nothing new. It can
            // still claim its own healthy notice that was already waiting, but never the unrecognized one.
            await run.AdvanceAsync(token);
            var retained = (await outbox.ClaimAsync(run.Claim(DateTimeOffset.UtcNow) with { RecipientHostId = sub.RecipientHostId }, token))
                .Where(w => w.DagRunOwner == run.Head.RunId && w.DagRunSubscriptionId is not null).ToArray();
            Assert.Equal(plantDelivered ? [waiting.OutboxRecordId] : [], retained.Select(w => w.OutboxRecordId));
            foreach (var notice in retained) Assert.True(await outbox.ReleaseAsync(notice.OutboxRecordId, notice.DispatchAttempt, token));
            var notices = (await outbox.ClaimAsync(run.Claim(DateTimeOffset.UtcNow) with { RecipientHostId = peer.RecipientHostId }, token))
                .Where(w => w.DagRunOwner == run.Head.RunId && w.DagRunSubscriptionId is not null).ToArray();
            Assert.Equal(peer.SubscriptionId, Assert.Single(notices).DagRunSubscriptionId);
            Assert.True(await outbox.MarkAsync(notices[0].OutboxRecordId, notices[0].DispatchAttempt, OutboxRecordState.Dispatched, token));
            await store.UnsubscribeDagRunAsync(peer.SubscriptionId, peer.RecipientHostId, token);
            Assert.False((await outbox.GetStateAsync(notices[0].OutboxRecordId, token)).HasValue);

            await fixture.PlantAsync(suspect, 1, token);
            Assert.Equal(1, await PruneCycleAsync(store, 1000, 1, token));
            foreach (var row in new[] { delivered, waiting })
                Assert.False((await outbox.GetStateAsync(row.OutboxRecordId, token)).HasValue);
        }
    }

    internal static async Task RetainedGroupsLeaveCapacityAsync(OutboxTargetStore fixture, CancellationToken token)
    {
        var store = fixture.Host.GetRequiredService<IWorkflowEventStore>();
        var (run, delivered, _) = await NoticeGroupAsync(store, token);
        await fixture.PlantAsync(delivered.OutboxRecordId.Value, Planted, token);
        await store.UnsubscribeDagRunAsync(run.Subscription.SubscriptionId, run.Subscription.RecipientHostId, token);
        async Task<DagRunSubscribeOutcomeV1> SubscribeAsync() => (await store.SubscribeDagRunAsync(
            new(Guid.NewGuid(), Guid.NewGuid(), run.Head.RunId, run.Head.StreamVersion, TimeSpan.FromSeconds(30)), token)).Outcome;
        for (var live = 0; live < 64; live++) Assert.Equal(DagRunSubscribeOutcomeV1.Subscribed, await SubscribeAsync());
        Assert.Equal(DagRunSubscribeOutcomeV1.CapacityExceeded, await SubscribeAsync());
        await fixture.PlantAsync(delivered.OutboxRecordId.Value, 1, token);
        Assert.Equal(1, await PruneCycleAsync(store, 1000, 1, token));
    }

    internal static async Task PruningPassesRetainedGroupsAsync(OutboxTargetStore fixture, CancellationToken token)
    {
        var store = fixture.Host.GetRequiredService<IWorkflowEventStore>();
        var outbox = (IWorkflowOutboxStore)store;
        var groups = new List<(WakeRun Run, OutboxWrite Delivered, OutboxWrite Waiting)>();
        for (var i = 0; i < 6; i++) groups.Add(await NoticeGroupAsync(store, token));
        // Protect the first, a middle and the last coordinate so retained rows meet every page edge.
        groups = [.. groups.OrderBy(g => g.Run.Subscription.SubscriptionId, Comparer<Guid>.Create(fixture.ComparePruneOrder))];
        var retained = new[] { groups[0], groups[2], groups[5] };
        foreach (var group in retained) await fixture.PlantAsync(group.Waiting.OutboxRecordId.Value, Planted, token);
        var kept = new List<string>();
        foreach (var group in retained)
            foreach (var row in new[] { group.Delivered, group.Waiting }) kept.Add(await fixture.RawAsync(row.OutboxRecordId.Value, token));
        foreach (var (run, _, _) in groups)
            await store.SubscribeDagRunAsync(run.Subscription with { AfterVersion = run.Head.StreamVersion, LeaseDuration = TimeSpan.FromMilliseconds(1) }, token);
        await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);

        // The first host stops partway through its scan. A replacement host finishes the cleanup.
        var removed = 0;
        for (var call = 0; call < 2; call++) removed += await store.PruneExpiredDagRunObserversAsync(1, token);
        Assert.InRange(removed, 0, 2);
        await using var reopened = fixture.Open();
        var replacement = reopened.GetRequiredService<IWorkflowEventStore>();
        await ((IWorkflowContractCatalog)replacement).InitializeAsync(token);
        Assert.Equal(3, removed + await PruneCycleAsync(replacement, 1, groups.Count, token));
        Assert.Equal(0, await PruneCycleAsync(replacement, 2, groups.Count, token));
        var after = new List<string>();
        foreach (var group in retained)
            foreach (var row in new[] { group.Delivered, group.Waiting }) after.Add(await fixture.RawAsync(row.OutboxRecordId.Value, token));
        Assert.Equal(kept, after);
        foreach (var group in groups.Except(retained))
            Assert.False((await outbox.GetStateAsync(group.Waiting.OutboxRecordId, token)).HasValue);

        foreach (var group in retained) await fixture.PlantAsync(group.Waiting.OutboxRecordId.Value, 1, token);
        Assert.Equal(3, await PruneCycleAsync(store, 1, retained.Length, token));
    }
}
