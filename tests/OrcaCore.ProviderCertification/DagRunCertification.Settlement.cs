using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    // One admitted run leaves a child start and an unaddressed progression notice in the outbox.
    internal static async Task<Guid> SeedOutboxAsync(IWorkflowEventStore store, CancellationToken token)
    {
        var run = Initial();
        Assert.True((await store.AppendAsync(Creation(run), token)).IsSuccess);
        var lease = await store.AcquireDagRunLeaseAsync(Request(run.RunId), token);
        Assert.Equal(DagRunLeaseOutcomeV1.Granted, lease.Outcome);
        Assert.True((await store.AppendAsync(Admit(run, lease.Fence!), token)).IsSuccess);
        Assert.Equal(DagRunLeaseOutcomeV1.Released, (await store.ReleaseDagRunLeaseAsync(lease.Fence!, token)).Outcome);
        return run.RunId;
    }

    // An addressed notice keeps its recipient and first usable version until one legal outcome is stored.
    internal static async Task RefusedMarksKeepAddressedWakeAsync(IWorkflowEventStore store, CancellationToken token)
    {
        var outbox = (IWorkflowOutboxStore)store;
        var run = await WakeRun.CreateAsync(store, 4, token);
        await run.AdvanceAsync(token);
        var wake = await run.ClaimAsync(outbox, DateTimeOffset.UtcNow, 2, token);
        async Task<OutboxWrite[]> ReadyAsync(Guid recipient) =>
            (await outbox.ClaimAsync(run.Claim(DateTimeOffset.UtcNow) with { RecipientHostId = recipient, LeaseDuration = TimeSpan.FromMinutes(5) }, token))
            .Where(w => w.DagRunSubscriptionId == run.Subscription.SubscriptionId).ToArray();

        foreach (var target in new[] { 0, 2, 999, -1 })
        {
            Assert.False(await outbox.MarkAsync(wake.OutboxRecordId, wake.DispatchAttempt, (OutboxRecordState)target, token));
            Assert.Empty(await ReadyAsync(run.Subscription.RecipientHostId));
            Assert.Empty(await ReadyAsync(Guid.NewGuid()));
        }
        await run.AdvanceAsync(token);
        Assert.Empty(await ReadyAsync(run.Subscription.RecipientHostId));
        Assert.True(await outbox.MarkAsync(wake.OutboxRecordId, wake.DispatchAttempt, OutboxRecordState.Dispatched, token));
        Assert.Empty(await ReadyAsync(run.Subscription.RecipientHostId));

        await run.AdvanceAsync(token);
        Assert.Empty(await ReadyAsync(Guid.NewGuid()));
        var next = Assert.Single(await ReadyAsync(run.Subscription.RecipientHostId));
        Assert.NotEqual(wake.OutboxRecordId, next.OutboxRecordId);
        Assert.Equal(1, next.DispatchAttempt);
        Assert.False(await outbox.MarkAsync(wake.OutboxRecordId, wake.DispatchAttempt, OutboxRecordState.Dispatched, token));
        Assert.True(await outbox.MarkAsync(next.OutboxRecordId, next.DispatchAttempt, OutboxRecordState.Dispatched, token));
    }
}
