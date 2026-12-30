using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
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

    // Both workers register the same gate, so either may own the pending workflow commit.
    public sealed class PendingLeaseHandoff
    {
        private readonly TaskCompletionSource<InstanceId> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Register(IServiceCollection services) =>
            services.AddSingleton<IDurableResourceLeaseCertificationGate>(new Gate(this));

        public Task<InstanceId> WaitAsync(CancellationToken token) => pending.Task.WaitAsync(token);
        public void Resume() => resume.TrySetResult();

        private sealed class Gate(PendingLeaseHandoff handoff) : IDurableResourceLeaseCertificationGate
        {
            public async ValueTask OnPostCommitAsync(DurableResourceLeaseCommitBarrierFact fact,
                CancellationToken cancellationToken = default)
            {
                if (fact.Barrier != DurableResourceLeaseCommitBarrier.WorkflowPendingObligationCommitted) return;
                handoff.pending.TrySetResult(fact.InstanceId);
                await handoff.resume.Task.WaitAsync(cancellationToken);
            }
        }
    }

    public sealed class CancellationHandoff(InstanceId instance) : ActivationHandoff
    {
        private protected override bool Matches(ExecutionGrant grant) =>
            grant.Instance == instance.Value && grant.Control == InstanceControl.Cancellation;

        public Task ReleaseAsync(IServiceProvider services, CancellationToken token) =>
            ReleaseCoreAsync(instance, services, token);
    }

    // A fresh workflow releases its first grant after committing the start, before the inline drive.
    public sealed class StartHandoff : ActivationHandoff
    {
        private protected override bool Matches(ExecutionGrant grant) =>
            grant is { Epoch: 1, Control: InstanceControl.None };

        public Task ReleaseAsync(InstanceId instance, IServiceProvider services, CancellationToken token) =>
            ReleaseCoreAsync(instance, services, token);
    }

    public abstract class ActivationHandoff
    {
        private protected abstract bool Matches(ExecutionGrant grant);
        private readonly Guid boot = Guid.CreateVersion7();
        private volatile bool armed = true;

        public void Register(IServiceCollection services) =>
            services.AddSingleton(provider =>
            {
                var events = provider.GetRequiredService<IWorkflowEventStore>();
                return new DurableCommandRuntime(events, provider.GetRequiredService<IResourcePoolStore>())
                {
                    ContinuationWake = provider.GetService<DurableContinuationWake>(),
                    AuthorityPort = new HandoffPort(this, (IInstanceAuthorityStore)events)
                };
            });

        private protected async Task ReleaseCoreAsync(InstanceId instance, IServiceProvider services, CancellationToken token)
        {
            armed = false;
            var store = (IInstanceAuthorityStore)services.GetRequiredService<IWorkflowEventStore>();
            Assert.True(await store.UpdateAuthorityAsync(instance.Value, (row, now) =>
                row.Current is { } grant && grant.Boot == boot && row.Release(grant, now, retry: true), token));
        }

        private sealed class HandoffPort(ActivationHandoff peer, IInstanceAuthorityStore inner) : IInstanceAuthorityStore
        {
            public ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token) => inner.UtcNowAsync(token);
            public ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null) =>
                inner.DiscoverExpiredAsync(limit, token, after);

            public ValueTask<T> UpdateAuthorityAsync<T>(Guid id, Func<InstanceAuthority, DateTimeOffset, T> apply,
                CancellationToken token) =>
                inner.UpdateAuthorityAsync(id, (row, now) =>
                {
                    var before = row.Current;
                    var result = apply(row, now);
                    // Take ownership under the same provider lock, before another worker can drive.
                    if (peer.armed && before is not null && peer.Matches(before) &&
                        row.Current is null && !row.Terminal)
                        Assert.NotNull(row.Take(peer.boot, Assert.IsType<string>(row.Partition), now, InstanceControl.None));
                    return result;
                }, token);
        }
    }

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
