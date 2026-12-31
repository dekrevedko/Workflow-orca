using System.Collections.Concurrent;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Concurrency;

namespace OrcaCore.Engine.Durable.Execution;

/// <summary>
/// Owns durable command processing collaborators that must be shared for one host process.
/// </summary>
internal sealed class DurableCommandRuntime
{
    private readonly InstanceLane lanes;
    private readonly ConcurrentDictionary<ExecutionResourceName, DurableLocalBudget> budgets = new();

    internal DurableLocalBudget.Visit? LocalAdmission(Hosting.ExecutionResourceCatalog catalog,
        ExecutionResourceName key, TimeProvider clock)
    {
        var profile = catalog.Profiles[key];
        return profile.Distributed ? null : new(budgets.GetOrAdd(key, _ => new(profile, this, clock)));
    }

    internal void RetireLocalWaits(Guid instance, Guid[] retained)
    {
        if (budgets.IsEmpty) return;
        foreach (var budget in budgets.Values) budget.Retire(instance, retained);
    }

    private readonly ConcurrentDictionary<Task, byte> residual = [];

    internal void RetainPhysical(Task settlement)
    {
        if (!residual.TryAdd(settlement, 0)) return;
        _ = settlement.ContinueWith(completed =>
        {
            _ = completed.Exception;
            residual.TryRemove(completed, out _);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal async Task DrainPhysicalAsync(CancellationToken token)
    {
        var pending = Task.WhenAll(residual.Keys);
        try { await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) when (pending.IsFaulted) { _ = pending.Exception; }
    }

    private readonly ConcurrentDictionary<InstanceId, StepCancellationScope> runningSteps = [];

    /// <summary>
    /// Initializes a new durable command runtime.
    /// </summary>
    /// <param name="eventStore">The durable event store used by command processors.</param>
    /// <param name="resourcePoolStore">The optional durable resource-pool store used by resource commands.</param>
    public DurableCommandRuntime(IWorkflowEventStore eventStore, IResourcePoolStore? resourcePoolStore = null)
        : this(eventStore, resourcePoolStore, onLaneEvicted: null)
    {
    }

    internal DurableCommandRuntime(
        IWorkflowEventStore eventStore,
        IResourcePoolStore? resourcePoolStore,
        Action<InstanceId>? onLaneEvicted)
    {
        ArgumentNullException.ThrowIfNull(eventStore);

        lanes = new InstanceLane(onLaneEvicted: onLaneEvicted);
        EventStore = eventStore;
        ResourcePoolStore = resourcePoolStore;
        if (resourcePoolStore is ResourceGovernance.IDurableResourceLeaseOwnershipStore governance)
        {
            Partition = governance.Partition ?? Partition;
            AuthorityPort = governance.Authority;
        }
    }

    internal Guid Boot { get; } = Guid.CreateVersion7();
    internal string? Partition { get; init; } = "default";
    internal IInstanceAuthorityStore? AuthorityPort { get; init; }
    internal IInstanceAuthorityStore? Authority => AuthorityPort ?? EventStore as IInstanceAuthorityStore;

    internal IWorkflowEventStore EventStore { get; }

    internal IResourcePoolStore? ResourcePoolStore { get; }

    internal int ActiveLaneCount => lanes.ActiveLaneCount;

    internal Driver.DurableContinuationWake? ContinuationWake { get; init; }
    internal DurableAdmissionWitnesses Admissions { get; } = new();

    internal async Task<DurableCommandResult> RunAsync(
        InstanceId instanceId,
        Func<CancellationToken, Task<DurableCommandResult>> operation,
        CancellationToken cancellationToken,
        InstanceControl control,
        bool inboxHandoff = false)
    {
        var captured = DurableInstanceOwner.For(instanceId);
        return await lanes.RunAsync(instanceId, async token =>
        {
            if (Authority is null) return await operation(token).ConfigureAwait(false);
            await using var acquired = captured is null
                ? await DurableInstanceOwner.TryTakeAsync(this, instanceId, control, token,
                    inboxHandoff: inboxHandoff).ConfigureAwait(false)
                : null;
            var owner = captured ?? acquired;
            if (owner is null || owner.Retired)
                return new DurableCommandResult(DurableCommandOutcome.Conflict,
                    "Another activation owns this workflow.", StreamVersion.Empty)
                {
                    Conflict = owner is null ? DurableCommandConflict.OwnerUnavailable : DurableCommandConflict.OwnerRetired
                };
            owner.Pulse();
            return await DurableInstanceOwner.WithinAsync(owner, () => operation(token)).ConfigureAwait(false);
        }, cancellationToken, control: control != InstanceControl.None).ConfigureAwait(false);
    }

    internal StepCancellationScope? TryEnterStep(InstanceId instanceId, CancellationToken cancellationToken, bool waitingForCapacity = false)
    {
        var scope = new StepCancellationScope(this, instanceId, cancellationToken) { WaitingForCapacity = waitingForCapacity };
        if (runningSteps.TryAdd(instanceId, scope)) return scope;
        scope.Dispose(); return null;
    }

    internal void RequestStepCancellation(InstanceId instanceId, bool forced = false, long? epoch = null)
    {
        if (runningSteps.TryGetValue(instanceId, out var scope) && (epoch is null || scope.Epoch == epoch))
        {
            scope.RequestOperatorCancellation(forced);
        }
    }

    internal bool HasRunningStep(InstanceId instanceId) =>
        runningSteps.TryGetValue(instanceId, out var scope) && !scope.WaitingForCapacity;

    internal sealed class StepCancellationScope : IDisposable
    {
        private readonly CancellationTokenSource cancellation;
        private readonly InstanceId instanceId;
        private readonly DurableCommandRuntime owner;
        private readonly TaskCompletionSource forcedStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task ForcedStop => forcedStop.Task;
        internal bool WaitingForCapacity { get; init; }
        internal long? Epoch { get; }
        internal PhysicalDispatch? Dispatch { get; set; }
        internal DurableLocalBudget.Visit? Local { get; set; }
        private int operatorCancellationRequested;
        private readonly object lifetime = new();
        private Task cancellationWork = Task.CompletedTask;
        private Task physicalCompletion = Task.CompletedTask;
        private bool disposed;

        internal void RetainUntil(Task attempt) => physicalCompletion = attempt;

        internal StepCancellationScope(
            DurableCommandRuntime owner,
            InstanceId instanceId,
            CancellationToken cancellationToken)
        {
            this.owner = owner;
            this.instanceId = instanceId;
            Epoch = DurableInstanceOwner.For(instanceId)?.Grant.Epoch;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        internal CancellationToken Token => cancellation.Token;

        internal bool OperatorCancellationRequested =>
            Volatile.Read(ref operatorCancellationRequested) != 0;

        private Exception? activityFailure;

        internal void SignalActivity(Exception? failure)
        {
            if (failure is not null) Interlocked.CompareExchange(ref activityFailure, failure, null);
            RequestOperatorCancellation();
        }

        internal void RequireActivity()
        {
            if (Volatile.Read(ref activityFailure) is { } error)
                throw new InvalidOperationException("Step activity observation failed.", error);
        }

        internal void RequestOperatorCancellation(bool forced = false)
        {
            lock (lifetime)
            {
                if (disposed) return;
                if (Interlocked.Exchange(ref operatorCancellationRequested, 1) == 0)
                    cancellationWork = cancellation.CancelAsync();
                if (forced) forcedStop.TrySetResult();
            }
        }

        public void Dispose()
        {
            lock (lifetime)
            {
                if (disposed) return;
                disposed = true;
            }

            owner.runningSteps.TryRemove(new KeyValuePair<InstanceId, StepCancellationScope>(instanceId, this));
            // A forced stop retires logical ownership immediately. The issued token
            // belongs to user code through physical return and callback completion.
            if (physicalCompletion.IsCompleted && cancellationWork.IsCompleted)
            {
                _ = cancellationWork.Exception;
                cancellation.Dispose();
                return;
            }

            _ = Task.WhenAll(cancellationWork, physicalCompletion).ContinueWith(completed =>
            {
                _ = completed.Exception;
                cancellation.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
