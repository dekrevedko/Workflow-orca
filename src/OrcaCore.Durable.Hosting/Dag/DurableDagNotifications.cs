using System.Collections.Concurrent;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;

namespace OrcaCore.Durable.Hosting.Dag;

internal sealed class DurableDagNotifications(IWorkflowEventStore events, DurableDagRunStore runs,
    DurableDagHostIdentity host, TimeProvider time)
{
    private readonly ConcurrentDictionary<Guid, Watch> watches = new();
    private readonly object sharedGate = new();
    private readonly Dictionary<ObservationKey, SharedWatch> sharedWatches = [];
    private readonly Dictionary<Guid, ChildBackoff> childBackoffs = [];
    private static readonly TimeSpan SubscriptionLease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RenewalInterval = TimeSpan.FromSeconds(8);

    internal bool TryDeliver(DurableDagReadyNoticeV1 notice)
    {
        if (notice.SubscriptionId is not { } id || !watches.TryGetValue(id, out var watch) ||
            watch.RunId != notice.RunId || notice.Version.Value <= watch.AfterVersion.Value)
            return false;
        watch.Signal.TrySetResult();
        return true;
    }

    internal async ValueTask<DagRunSnapshotV1> WaitForTerminalAsync(Guid runId, CancellationToken token)
    {
        var snapshot = await ReadAsync(runId, token).ConfigureAwait(false);
        while (snapshot.State is not (DagRunStateV1.Succeeded or DagRunStateV1.Failed or DagRunStateV1.Cancelled))
            snapshot = await WaitForChangeAsync(runId, snapshot.StreamVersion, token).ConfigureAwait(false);
        return snapshot;
    }

    internal ValueTask<DagRunSnapshotV1> WaitForChangeAsync(Guid runId, StreamVersion afterVersion, CancellationToken token) =>
        ShareAsync(new(runId, afterVersion), stop => WaitForChangeCoreAsync(runId, afterVersion, stop), token);

    internal ChildObservation ObserveChild(Guid runId)
    {
        lock (sharedGate)
        {
            if (!childBackoffs.TryGetValue(runId, out var backoff))
            {
                backoff = new();
                childBackoffs.Add(runId, backoff);
            }
            backoff.Callers++;
        }
        return new(this, runId);
    }

    private ValueTask<DagRunSnapshotV1> RecheckForChildAsync(Guid runId, CancellationToken token) =>
        ShareAsync(new(runId, null), async stop =>
        {
            int delay;
            lock (sharedGate)
            {
                var backoff = childBackoffs[runId];
                delay = backoff.Milliseconds;
                backoff.Milliseconds = Math.Min(2_000, delay * 2);
            }
            var jittered = Random.Shared.Next(Math.Max(250, delay * 4 / 5), Math.Min(2_000, delay * 6 / 5) + 1);
            await Task.Delay(TimeSpan.FromMilliseconds(jittered), time, stop).ConfigureAwait(false);
            return await ReadAsync(runId, stop).ConfigureAwait(false);
        }, token);

    private async ValueTask<DagRunSnapshotV1> ShareAsync(ObservationKey key,
        Func<CancellationToken, Task<DagRunSnapshotV1>> start, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            SharedWatch shared;
            bool attached;
            lock (sharedGate)
            {
                if (!sharedWatches.TryGetValue(key, out shared!))
                {
                    shared = new SharedWatch(start);
                    sharedWatches.Add(key, shared);
                }
                // A completed read belongs to callers already attached. Keep the slot until its cleanup settles.
                attached = !shared.Draining && !(shared.Result.IsValueCreated && shared.Result.Value.IsCompleted);
                if (attached) shared.Callers++;
            }

            if (!attached)
            {
                await shared.Drained.Task.WaitAsync(token).ConfigureAwait(false);
                continue;
            }
            try
            {
                return await shared.Result.Value.WaitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                await DetachAsync(key, shared).ConfigureAwait(false);
            }
        }
    }

    private async Task DetachAsync(ObservationKey key, SharedWatch shared)
    {
        lock (sharedGate)
        {
            if (--shared.Callers != 0) return;
            shared.Draining = true;
        }
        try
        {
            await shared.Stop.CancelAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)shared.Result.Value).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            shared.Stop.Dispose();
            lock (sharedGate) sharedWatches.Remove(key);
            shared.Drained.TrySetResult();
        }
    }

    private async Task<DagRunSnapshotV1> WaitForChangeCoreAsync(Guid runId, StreamVersion afterVersion, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var id = Guid.CreateVersion7();
            var watch = new Watch(runId, afterVersion);
            if (!watches.TryAdd(id, watch)) throw new InvalidOperationException("DAG observer identity collision.");
            var subscription = new DagRunSubscriptionV1(id, host.HostId, runId, afterVersion, SubscriptionLease);
            // A provider failure can leave the outcome unknown. Cleanup still addresses only this identity.
            var mayOwnSubscription = true;
            try
            {
                var subscribed = await events.SubscribeDagRunAsync(subscription, token).ConfigureAwait(false);
                mayOwnSubscription = subscribed.Outcome == DagRunSubscribeOutcomeV1.Subscribed;
                if (mayOwnSubscription)
                {
                    lock (sharedGate)
                        if (childBackoffs.TryGetValue(runId, out var backoff)) backoff.Milliseconds = 250;
                }
                if (subscribed.Outcome == DagRunSubscribeOutcomeV1.NotFound)
                    throw new InvalidOperationException("DAG run does not exist.");
                var current = await ReadAsync(runId, token).ConfigureAwait(false);
                if (subscribed.Outcome == DagRunSubscribeOutcomeV1.CapacityExceeded)
                    return RequireSettledAfterCapacity(current, afterVersion);
                if (current.StreamVersion.Value > afterVersion.Value) return current;
                if (subscribed.Outcome == DagRunSubscribeOutcomeV1.AlreadyChanged) continue;
                var capacityExceeded = false;
                while (!watch.Signal.Task.IsCompleted)
                {
                    using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var delay = Task.Delay(RenewalInterval, time, timer.Token);
                    var completed = await Task.WhenAny(watch.Signal.Task, delay).ConfigureAwait(false);
                    await timer.CancelAsync().ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (completed == watch.Signal.Task) break;
                    var renewed = await events.SubscribeDagRunAsync(subscription, token).ConfigureAwait(false);
                    capacityExceeded = renewed.Outcome == DagRunSubscribeOutcomeV1.CapacityExceeded;
                    if (capacityExceeded) break;
                    if (renewed.Outcome == DagRunSubscribeOutcomeV1.AlreadyChanged) break;
                    if (renewed.Outcome == DagRunSubscribeOutcomeV1.NotFound)
                        throw new InvalidOperationException("DAG run no longer exists.");
                }
                current = await ReadAsync(runId, token).ConfigureAwait(false);
                if (capacityExceeded) return RequireSettledAfterCapacity(current, afterVersion);
                if (current.StreamVersion.Value > afterVersion.Value) return current;
            }
            finally
            {
                watches.TryRemove(id, out _);
                if (mayOwnSubscription)
                {
                    using var cleanup = new CancellationTokenSource(SubscriptionLease, time);
                    await events.UnsubscribeDagRunAsync(id, host.HostId, cleanup.Token).ConfigureAwait(false);
                }
            }
        }
    }

    private async ValueTask<DagRunSnapshotV1> ReadAsync(Guid id, CancellationToken token) =>
        await runs.ReadAsync(id, token).ConfigureAwait(false) ?? throw new InvalidOperationException("DAG run does not exist.");

    private static DagRunSnapshotV1 RequireSettledAfterCapacity(DagRunSnapshotV1 current, StreamVersion afterVersion) =>
        current.StreamVersion.Value > afterVersion.Value &&
        current.State is (DagRunStateV1.Succeeded or DagRunStateV1.Failed or DagRunStateV1.Cancelled or DagRunStateV1.IntegrityFault)
            ? current : throw new DurableDagObserverCapacityException();

    // A null version identifies the separate, child-only recheck lane.
    private readonly record struct ObservationKey(Guid RunId, StreamVersion? AfterVersion);

    private sealed class ChildBackoff
    {
        internal int Milliseconds = 250;
        internal int Callers;
    }

    internal sealed class ChildObservation(DurableDagNotifications owner, Guid runId) : IDisposable
    {
        internal ValueTask<DagRunSnapshotV1> RecheckAsync(CancellationToken token) => owner.RecheckForChildAsync(runId, token);

        public void Dispose()
        {
            lock (owner.sharedGate)
                if (--owner.childBackoffs[runId].Callers == 0) owner.childBackoffs.Remove(runId);
        }
    }

    private sealed record Watch(Guid RunId, StreamVersion AfterVersion)
    {
        internal TaskCompletionSource Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class SharedWatch
    {
        internal SharedWatch(Func<CancellationToken, Task<DagRunSnapshotV1>> start) =>
            Result = new(() => start(Stop.Token));

        internal CancellationTokenSource Stop { get; } = new();
        internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Lazy<Task<DagRunSnapshotV1>> Result { get; }
        internal int Callers;
        internal bool Draining;
    }
}

internal sealed class DurableDagObserverCapacityException : Exception
{
    internal int Limit => DagRunSubscriptionV1.MaximumLivePerRun;
}
