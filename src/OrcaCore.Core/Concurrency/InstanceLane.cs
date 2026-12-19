using System.Collections.Concurrent;
using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Core.Concurrency;

internal sealed class InstanceLane
{
    private const int LaneCapacity = 1024;
    private const int ControlCapacity = 64;
    private const int MaxControlBurst = 8;
    private const int TurnLimit = 64;

    // This marker detects waits on the current reader. It is never a grant:
    // the owner capability must be explicitly captured by the submitted operation.
    private static readonly AsyncLocal<ReaderTurn?> Current = new();

    private readonly ConcurrentDictionary<InstanceId, Lane> lanes = [];
    private readonly Action<InstanceId>? onLaneEvicted;
    private readonly Action<InstanceId>? onWorkItemEnqueued;
    private readonly Action<InstanceId>? onLaneSelected;

    public InstanceLane(
        Action<InstanceId>? onWorkItemEnqueued = null,
        Action<InstanceId>? onLaneEvicted = null,
        Action<InstanceId>? onLaneSelected = null)
    {
        this.onWorkItemEnqueued = onWorkItemEnqueued;
        this.onLaneEvicted = onLaneEvicted;
        this.onLaneSelected = onLaneSelected;
    }

    public int ActiveLaneCount => lanes.Count;

    public async Task RunAsync(
        InstanceId instanceId,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);

        await RunAsync<object?>(
            instanceId,
            async token =>
            {
                await operation(token).ConfigureAwait(false);
                return null;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<T> RunAsync<T>(
        InstanceId instanceId,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        bool control = false)
    {
        ArgumentNullException.ThrowIfNull(operation);

        var parent = Current.Value;
        for (var turn = parent; turn is not null; turn = turn.Parent)
        {
            if (turn.IsActive(this, instanceId))
                throw new InvalidOperationException("An instance reader cannot wait on its own queue.");
        }

        var workItem = new LaneWorkItem<T>(operation, cancellationToken, new ReaderTurn(this, instanceId, parent));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lane = lanes.GetOrAdd(instanceId, static (id, owner) => new Lane(id, owner), this);
            onLaneSelected?.Invoke(instanceId);
            if (await lane.TryEnqueueAsync(workItem, control, cancellationToken).ConfigureAwait(false))
                return await workItem.Completion.Task.ConfigureAwait(false);

            TryRemoveLane(instanceId, lane);
        }
    }

    private bool TryRemoveLane(InstanceId instanceId, Lane lane)
    {
        var removed = lanes.TryRemove(new KeyValuePair<InstanceId, Lane>(instanceId, lane));
        if (removed)
        {
            onLaneEvicted?.Invoke(instanceId);
        }

        return removed;
    }

    // No reader is started by the dictionary factory. Concurrent GetOrAdd callers can
    // construct several candidates and only the published lane may run a turn.
    private sealed class Lane(InstanceId instanceId, InstanceLane owner)
    {
        private readonly Lock gate = new();
        private readonly Queue<ILaneWorkItem> ordinary = new();
        private readonly Queue<ILaneWorkItem> priority = new();
        private readonly SemaphoreSlim capacity = new(LaneCapacity, LaneCapacity);
        private readonly SemaphoreSlim reserved = new(ControlCapacity, ControlCapacity);
        private bool running;
        private bool retired;

        internal async ValueTask<bool> TryEnqueueAsync(ILaneWorkItem item, bool control, CancellationToken token)
        {
            var permits = control ? reserved : capacity;
            // Cancellation after publication must not strand a never-started lane.
            // Its first permit is always free. The reader checks the token before
            // invoking the operation. A full lane already has a reader to retire it.
            if (!permits.Wait(0)) await permits.WaitAsync(token).ConfigureAwait(false);
            bool start;
            lock (gate)
            {
                if (retired)
                {
                    permits.Release();
                    return false;
                }

                (control ? priority : ordinary).Enqueue(item);
                start = !running;
                running = true;
            }
            try { owner.onWorkItemEnqueued?.Invoke(instanceId); }
            finally
            {
                // A synchronous prefix may block. Never run it on the submitter
                // or flow that caller's ambient context into unrelated operations.
                if (start)
                    ThreadPool.UnsafeQueueUserWorkItem(static reader => _ = reader.ProcessAsync(), this, preferLocal: false);
            }
            return true;
        }

        private async Task ProcessAsync()
        {
            var turn = 0;
            var burst = 0;
            while (true)
            {
                ILaneWorkItem? item;
                lock (gate)
                {
                    if ((burst < MaxControlBurst || ordinary.Count == 0) && priority.TryDequeue(out item))
                    {
                        reserved.Release();
                        burst++;
                    }
                    else if (ordinary.TryDequeue(out item))
                    {
                        capacity.Release();
                        burst = 0;
                    }
                    else
                    {
                        // No drain after retirement. Every accepted operation has finished.
                        retired = true;
                        break;
                    }
                }

                await item.ExecuteAsync().ConfigureAwait(false);
                if (++turn == TurnLimit)
                {
                    turn = 0;
                    await Task.Yield();
                }
            }

            owner.TryRemoveLane(instanceId, this);
        }
    }

    private interface ILaneWorkItem
    {
        ValueTask ExecuteAsync();
    }

    private sealed class ReaderTurn(InstanceLane lane, InstanceId key, ReaderTurn? parent)
    {
        private InstanceLane? owner = lane;
        internal ReaderTurn? Parent => parent;
        internal bool IsActive(InstanceLane candidate, InstanceId id) =>
            ReferenceEquals(Volatile.Read(ref owner), candidate) && key.Equals(id);
        internal void Complete() => Volatile.Write(ref owner, null);
    }

    private sealed class LaneWorkItem<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        ReaderTurn turn) : ILaneWorkItem
    {
        internal TaskCompletionSource<T> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // A new reader has no ambient tenant or tracing data. Restore only the
        // context of this command, including across a yield or delayed admission.
        private readonly ExecutionContext? context = ExecutionContext.Capture();
        private ValueTask execution;

        public ValueTask ExecuteAsync()
        {
            if (context is null) return InvokeAsync();
            ExecutionContext.Run(context, static state =>
            {
                var item = (LaneWorkItem<T>)state!;
                item.execution = item.InvokeAsync();
            }, this);
            return execution;
        }

        private async ValueTask InvokeAsync()
        {
            var previous = Current.Value;
            Current.Value = turn;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await operation(cancellationToken).ConfigureAwait(false);
                Completion.TrySetResult(result);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception exception)
            {
                Completion.TrySetException(exception);
            }
            finally
            {
                // Work spawned inside the turn can outlive it. An inherited stale
                // marker must not reject a later call on the same logical key.
                turn.Complete();
                Current.Value = previous;
            }
        }
    }
}
