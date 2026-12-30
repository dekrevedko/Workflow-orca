using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Hosting;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal sealed class InstanceExecutionLane
{
    private const int LaneCapacity = 1024;

    private readonly ConcurrentDictionary<InstanceId, Lane> lanes = [];
    private readonly object creationGate = new();
    internal EphemeralHostLifetime? HostLifetime { get; set; }
    private readonly Action<InstanceId>? onLaneEvicted;
    private readonly Action<InstanceId>? onWorkItemEnqueued;

    internal InstanceExecutionLane(
        Action<InstanceId>? onWorkItemEnqueued = null,
        Action<InstanceId>? onLaneEvicted = null)
    {
        this.onWorkItemEnqueued = onWorkItemEnqueued;
        this.onLaneEvicted = onLaneEvicted;
    }

    internal int ActiveLaneCount => lanes.Count;

    internal async Task RunAsync(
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

    internal Task<T> RunAsync<T>(
        InstanceId instanceId,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken) =>
        EnqueueAsync(instanceId, (_, token) => operation(token), cancellationToken, control: false);

    // A control executes on the same reader. Its only privilege during a supervised
    // invocation is to signal, fence or observe that invocation.
    internal Task<T> RunControlAsync<T>(InstanceId id, Func<bool, T> control) =>
        EnqueueAsync(id, (active, _) => Task.FromResult(control(active)), CancellationToken.None, control: true);

    internal Task ObserveInvocationAsync(IWorkflowInstance instance, Task result) =>
        lanes[instance.InstanceId].ObserveInvocationAsync(instance, result);

    internal Task CheckpointAsync(IWorkflowInstance instance) =>
        lanes[instance.InstanceId].ObserveInvocationAsync(instance, Task.CompletedTask, active: false);

    private async Task<T> EnqueueAsync<T>(
        InstanceId instanceId,
        Func<bool, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        bool control)
    {
        ArgumentNullException.ThrowIfNull(operation);

        using var admission = HostLifetime?.Own();
        var workItem = new LaneWorkItem<T>(operation, cancellationToken);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Lane lane;
            lock (creationGate)
            {
                if (!lanes.TryGetValue(instanceId, out lane!))
                {
                    lane = new Lane(instanceId, this);
                    lanes[instanceId] = lane;
                }
            }
            if (await lane.TryEnqueueAsync(workItem, control, cancellationToken).ConfigureAwait(false))
            {
                try { onWorkItemEnqueued?.Invoke(instanceId); }
                catch (Exception error)
                {
                    var original = ExceptionDispatchInfo.Capture(error);
                    // Enqueue already transferred ownership to the lane. Observe
                    // that exact item before reporting the notification failure,
                    // so its caller can fence an instance initialized in flight.
                    try { await workItem.Completion.Task.ConfigureAwait(false); }
                    catch (Exception) { /* The earlier enqueue failure remains authoritative. */ }
                    original.Throw();
                }
                return await workItem.Completion.Task.ConfigureAwait(false);
            }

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

    private sealed class Lane
    {
        private readonly object gate = new();
        private readonly Queue<ILaneWorkItem> ordinary = new();
        private readonly Queue<ILaneWorkItem> controls = new();
        private readonly SemaphoreSlim slots = new(LaneCapacity, LaneCapacity);
        private readonly SemaphoreSlim controlSlots = new(16, 16);
        private readonly InstanceId instanceId;
        private InstanceExecutionLane? owner;
        private readonly EphemeralHostLifetime.Lease? ownership;
        private TaskCompletionSource? controlReady;
        private bool started;
        private bool retired;

        internal Lane(InstanceId instanceId, InstanceExecutionLane owner)
        {
            this.instanceId = instanceId;
            this.owner = owner;
            ownership = owner.HostLifetime?.Own();
        }

        internal async Task<bool> TryEnqueueAsync(ILaneWorkItem workItem, bool control, CancellationToken cancellationToken)
        {
            // The first enqueue always has a free slot, even if its caller cancels
            // concurrently. The reader observes that cancellation and retires.
            var capacity = control ? controlSlots : slots;
            if (!capacity.Wait(0))
                await capacity.WaitAsync(cancellationToken).ConfigureAwait(false);
            bool start;
            lock (gate)
            {
                if (retired)
                {
                    capacity.Release();
                    return false;
                }
                (control ? controls : ordinary).Enqueue(workItem);
                if (control) controlReady?.TrySetResult();
                start = !started;
                started = true;
            }
            if (start) _ = Task.Run(ProcessAsync, CancellationToken.None);
            return true;
        }

        // Invoked by the reader only, after dispatching a detached copy. A callback
        // can never run the interpreter or drain ordinary work while it is in flight.
        internal async Task ObserveInvocationAsync(IWorkflowInstance instance, Task result, bool active = true)
        {
            while (!instance.Lifetime.IsTerminal)
            {
                TaskCompletionSource? signal = null;
                ILaneWorkItem? control;
                lock (gate)
                {
                    if (!controls.TryDequeue(out control))
                    {
                        // A synchronous return must not bypass an earlier queued stop.
                        if (result.IsCompleted) return;
                        signal = controlReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                }
                if (control is not null)
                {
                    controlSlots.Release();
                    await control.ExecuteAsync(active).ConfigureAwait(false);
                    continue;
                }
                await Task.WhenAny(signal!.Task, result).ConfigureAwait(false);
                lock (gate) controlReady = null;
            }
        }

        private async Task ProcessAsync()
        {
            try
            {
                var budget = 64;
                while (true)
                {
                    ILaneWorkItem? workItem;
                    lock (gate)
                    {
                        if (!controls.TryDequeue(out workItem))
                        {
                            if (!ordinary.TryDequeue(out workItem))
                            {
                                // Retirement and enqueue share one linearization point.
                                retired = true;
                                return;
                            }
                            slots.Release();
                        }
                        else controlSlots.Release();
                    }
                    await workItem.ExecuteAsync(active: false).ConfigureAwait(false);
                    if (--budget == 0)
                    {
                        await Task.Yield();
                        budget = 64;
                    }
                }
            }
            finally { Retire(); }
        }

        private void Retire()
        {
            using var reader = ownership;
            // The reader retires once. Its task can still be unwinding after the
            // lease is released, so it must no longer root the host through this lane.
            var parent = owner!;
            owner = null;
            try { parent.TryRemoveLane(instanceId, this); }
            catch (Exception) { parent.HostLifetime?.Fault(); }
        }
    }

    private interface ILaneWorkItem
    {
        ValueTask ExecuteAsync(bool active);
    }

    private sealed class LaneWorkItem<T>(
        Func<bool, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken) : ILaneWorkItem
    {
        internal TaskCompletionSource<T> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask ExecuteAsync(bool active)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await operation(active, cancellationToken).ConfigureAwait(false);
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
        }
    }
}
