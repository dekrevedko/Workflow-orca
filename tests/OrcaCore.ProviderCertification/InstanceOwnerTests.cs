using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-648")]
public sealed class InMemoryInstanceOwnerTests
{
    [Fact]
    [Trait("AC", "AC-650")]
    public async Task SharedDevelopmentStoreRejectsOldOwner()
    {
        using var provider = InMemoryProviderPorts.Create();
        await InstanceOwnerTests.VerifyStoreAsync(provider.EventStore, TestContext.Current.CancellationToken);
    }

}

public static class InstanceOwnerTests
{
    // For deliberate corruption and historical reconstruction only. Production
    // writers cannot use an unstamped append to simulate an old or damaged history.
    public static async Task<Abstractions.Primitives.Result<AppendEventsResult>> AppendFixtureAsync(
        IWorkflowEventStore store, ProviderCommitBatch batch, CancellationToken token)
    {
        if (GovernanceFence.Owner.Value is { } grantInScope && grantInScope.Instance == batch.StreamId.InstanceId.Value)
            return await store.AppendAsync(batch with { Owner = grantInScope }, token);
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var id = batch.StreamId.InstanceId.Value;
        var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(id,
            (row, now) => row.Take(Guid.NewGuid(), Assert.IsType<string>(row.Partition), now, InstanceControl.None), token));
        try { return await store.AppendAsync(batch with { Owner = grant }, token); }
        finally
        {
            Assert.True(await authority.UpdateAuthorityAsync(id,
                (row, now) => row.Release(grant, now, false), token));
        }
    }

    internal static async Task<T> UnderGrantAsync<T>(IWorkflowEventStore store, InstanceId instance,
        Func<Task<T>> operation, CancellationToken token)
    {
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(instance.Value,
            (row, now) => row.Take(Guid.NewGuid(), Assert.IsType<string>(row.Partition), now, InstanceControl.None), token));
        var prior = GovernanceFence.Owner.Value;
        GovernanceFence.Owner.Value = grant;
        try { return await operation(); }
        finally
        {
            GovernanceFence.Owner.Value = prior;
            await authority.UpdateAuthorityAsync(instance.Value, (row, now) => row.Release(grant, now, false), token);
        }
    }

    internal static async Task ExpireOwnerAsync(IWorkflowEventStore store, InstanceId instance, CancellationToken token)
    {
        // Advance only the provider's execution clock, preserving the original
        // application clock schedule. The committed floor makes rollback safe.
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var clock = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var original = clock.TestUtcNow;
        var expiry = await authority.UpdateAuthorityAsync(instance.Value, (row, _) => row.Until, token);
        try
        {
            clock.TestUtcNow = () => expiry;
            Assert.False(await authority.UpdateAuthorityAsync(instance.Value,
                (row, time) => row.Owns(Assert.IsType<ExecutionGrant>(row.Current), time), token));
        }
        finally { clock.TestUtcNow = original; }
    }

    public static void AdvanceClaimClock(IWorkflowEventStore store, TimeSpan delta)
    {
        var time = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var target = (time.TestUtcNow?.Invoke() ?? DateTimeOffset.UtcNow) + delta + TimeSpan.FromSeconds(1);
        time.TestUtcNow = () => target;
    }

    public static async Task VerifyStoreAsync(IWorkflowEventStore store, CancellationToken token, IWorkflowEventStore? peer = null)
    {
        peer ??= store;
        var first = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        var second = Assert.IsAssignableFrom<IInstanceAuthorityStore>(peer);
        var clockA = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var clockB = Assert.IsAssignableFrom<IFencedTimerScheduler>(peer).InstanceAuthorityClock;
        var originalA = clockA.TestUtcNow;
        var originalB = clockB.TestUtcNow;
        var now = DateTimeOffset.UtcNow;
        clockA.TestUtcNow = clockB.TestUtcNow = () => now;
        var id = Guid.NewGuid();
        var instance = InstanceId.Parse(id.ToString());
        var boot = Guid.NewGuid();
        try
        {
            var old = Assert.IsType<ExecutionGrant>(await first.UpdateAuthorityAsync(id,
                (row, time) => row.Take(boot, "ledger", time, InstanceControl.None), token));
            Assert.Null(await second.UpdateAuthorityAsync(id,
                (row, time) => row.Take(Guid.NewGuid(), "ledger", time, InstanceControl.None), token));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await second.UpdateAuthorityAsync(id, (row, time) =>
                    row.Take(boot, "other", time, InstanceControl.None), token));
            var dispatch = new PhysicalDispatch(Guid.NewGuid(), old, 0, "submit", 1, true);
            Assert.True(await first.UpdateAuthorityAsync(id, (row, time) => row.Admit(dispatch, time), token));
            var batch = new ProviderCommitBatch
            {
                StreamId = new(instance), ExpectedVersion = StreamVersion.Empty, Owner = old,
                Events = [new WorkflowStartedEvent
                {
                    EventId = EventId.Create(Guid.NewGuid().ToString("N")), InstanceId = instance,
                    CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = now,
                    DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
                }]
            };
            now += TimeSpan.FromSeconds(30);
            Assert.Contains(id, await second.DiscoverExpiredAsync(1024, token));
            Assert.Null(await first.UpdateAuthorityAsync(id, (row, time) => row.Renew(old, time), token));
            now -= TimeSpan.FromSeconds(1);
            Assert.False(await first.UpdateAuthorityAsync(id, (row, time) => row.Owns(old, time), token));
            // Same boot, same stream, same control revision. Only the epoch distinguishes the packet.
            var current = Assert.IsType<ExecutionGrant>(await second.UpdateAuthorityAsync(id,
                (row, time) => row.Take(boot, "ledger", time, InstanceControl.None), token));
            Assert.Equal(old with { Epoch = old.Epoch + 1 }, current);
            Assert.False(await first.UpdateAuthorityAsync(id, (row, time) => row.Release(old, time, false), token));
            Assert.False((await store.AppendAsync(batch, token)).IsSuccess);
            Assert.False((await store.AppendAsync(batch with { Owner = null }, token)).IsSuccess);
            // A result can sit behind a lock for longer than its attempt budget.
            // Stream, epoch and control revision remain unchanged throughout.
            var timed = new PhysicalDispatch(Guid.NewGuid(), current, 0, "short", 1, false, now.AddSeconds(5));
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.Admit(timed, time), token));
            var pending = batch with { Owner = current, OwnerDecision = new DispatchDecision(timed, false) };
            Assert.False((await peer.AppendAsync(pending, token)).IsSuccess);
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.RecordReturn(timed, time), token));
            Assert.False((await peer.AppendAsync(pending with
            {
                OwnerDecision = new DispatchDecision(timed with { Attempt = 2 }, false)
            }, token)).IsSuccess);
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.Allows(pending, time), token));
            now = timed.Deadline!.Value;
            Assert.False((await peer.AppendAsync(pending, token)).IsSuccess);
            Assert.True((await peer.AppendAsync(batch with { Owner = current }, token)).IsSuccess);
            var retry = dispatch with { Id = Guid.NewGuid(), Grant = current };
            Assert.False(await second.UpdateAuthorityAsync(id, (row, time) => row.Admit(retry, time), token));
            Assert.False(await first.UpdateAuthorityAsync(id,
                (row, time) => row.RecordReturn(dispatch with { Grant = current }, time), token));
            Assert.True(await first.UpdateAuthorityAsync(id, (row, time) => row.RecordReturn(dispatch, time), token));
            Assert.True(await first.UpdateAuthorityAsync(id, (row, time) => row.RecordReturn(dispatch, time), token));
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.Admit(retry, time), token));
            var stop = Assert.IsType<ExecutionGrant>(await first.UpdateAuthorityAsync(id,
                (row, time) => row.Take(Guid.NewGuid(), "ledger", time, InstanceControl.Cancellation), token));
            Assert.False(await second.UpdateAuthorityAsync(id, (row, time) => row.Owns(current, time), token));
            Assert.True(await first.UpdateAuthorityAsync(id, (row, time) => row.IsActive(time), token));
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.RecordReturn(retry, time), token));
            Assert.False(await first.UpdateAuthorityAsync(id, (row, time) => row.IsActive(time), token));
            now += TimeSpan.FromSeconds(5);
            Assert.Contains(id, await second.DiscoverExpiredAsync(1024, token));
            var adopted = Assert.IsType<ExecutionGrant>(await second.UpdateAuthorityAsync(id,
                (row, time) => row.Take(Guid.NewGuid(), "ledger", time, InstanceControl.None), token));
            Assert.Equal(InstanceControl.Cancellation, adopted.Control);
            Assert.Equal(stop.ControlRevision, adopted.ControlRevision);
            Assert.False(await first.UpdateAuthorityAsync(id, (row, time) => row.Release(stop, time, false), token));
            Assert.True(await second.UpdateAuthorityAsync(id, (row, time) => row.Release(adopted, time, false), token));
        }
        finally
        {
            clockA.TestUtcNow = originalA;
            clockB.TestUtcNow = originalB;
        }
    }
}
