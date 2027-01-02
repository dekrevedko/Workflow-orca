using System.Collections.ObjectModel;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Hosting;

namespace OrcaCore.Engine.Durable.Execution;

/// <summary>One key on one host. A queued request owns no lane or worker. Only
/// dispatches awaiting confirmation or physical return occupy the local budget.</summary>
internal sealed class DurableLocalBudget(ExecutionResourceProfile profile, DurableCommandRuntime runtime, TimeProvider clock)
{
    private static readonly TimeSpan Recovery = TimeSpan.FromSeconds(5);
    private readonly long origin = clock.GetTimestamp();
    private TimeSpan Now => clock.GetElapsedTime(origin);
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Request> waiting = [];
    private readonly LinkedList<Request> queue = [];
    private readonly Dictionary<Guid, HashSet<Request>> instances = [];
    private readonly Dictionary<string, int> classes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Lane> lanes = [];
    private readonly HashSet<(Guid, string)> provisional = [];
    private int active;
    private int rotation;
    private long revision;
    private long sequence;

    private sealed class Lane
    {
        internal readonly Queue<TimeSpan> Starts = new();
        internal int Reserved;
        internal int Active;
    }

    private sealed class Request(Guid id, Guid instance, string operation, string? workload, long order, TimeSpan since)
    {
        internal readonly Guid Id = id;
        internal readonly (Guid Instance, string Operation) Coordinate = (instance, operation);
        internal readonly string? Class = workload;
        internal readonly long Order = order;
        internal readonly TimeSpan Since = since;
        internal TimeSpan Review;
        internal AdmissionChange Watch;
        internal bool Published;
        internal bool Checking;
        internal TimeSpan? Signalled;
        internal LinkedListNode<Request>? Node;
    }

    private void Change(AdmissionChange change)
    {
        revision++;
        if (profile.Custom is null) return;
        foreach (var item in queue)
            if ((item.Watch & change) != 0) item.Review = default;
    }

    private void Index(Request item)
    {
        waiting.Add(item.Id, item);
        if (!instances.TryGetValue(item.Coordinate.Instance, out var group))
            instances[item.Coordinate.Instance] = group = [];
        group.Add(item);
        Change(AdmissionChange.Demand);
    }

    internal void Retire(Guid instance, Guid[] retained)
    {
        lock (gate)
        {
            if (!instances.TryGetValue(instance, out var requests)) return;
            foreach (var item in requests.ToArray())
                if (item.Published && !retained.Contains(item.Id)) Remove(item);
            Notify();
        }
    }

    private void Remove(Request item)
    {
        if (item.Node?.List is null) return;
        queue.Remove(item.Node);
        waiting.Remove(item.Id);
        var group = instances[item.Coordinate.Instance];
        group.Remove(item);
        if (group.Count == 0) instances.Remove(item.Coordinate.Instance);
        Change(AdmissionChange.Demand);
    }

    private bool ClassFull(Request item) => item.Class is { } key && classes.GetValueOrDefault(key) >= profile.Classes[key];

    private Request? Oldest(TimeSpan now) => queue.FirstOrDefault(item =>
        !ClassFull(item) && !provisional.Contains(item.Coordinate) && item.Review <= now);

    private static TimeSpan Earlier(TimeSpan x, TimeSpan y) => x < y ? x : y;

    private Lane? Available(TimeSpan now, ref TimeSpan delay)
    {
        if (active >= profile.Ceiling) return null;
        var perLane = profile.Rate is { PerLane: true };
        var count = perLane ? profile.Ceiling!.Value : 1;
        for (var i = 0; i < count; i++)
        {
            var index = (int)(((long)rotation + i) % count);
            if (!lanes.TryGetValue(index, out var lane)) lanes[index] = lane = new Lane();
            if (perLane && lane.Active > 0) continue;
            if (profile.Rate is { } rate)
            {
                while (lane.Starts.TryPeek(out var start) && now - start >= rate.Interval)
                    lane.Starts.Dequeue();
                if (lane.Starts.Count + lane.Reserved >= rate.Count)
                {
                    if (lane.Starts.TryPeek(out var first))
                        delay = Earlier(delay, rate.Interval - (now - first));
                    continue;
                }
            }
            rotation = index;
            return lane;
        }
        return null;
    }

    // Only a committed intent may be signalled. Rechecking here as well as at
    // publication closes a return racing the wait append in either order.
    private void Notify()
    {
        if (queue.Count == 0 || active >= profile.Ceiling) return;
        var now = Now;
        var delay = Recovery;
        // A different host may consume a previously signalled intent.
        // Revalidate a contested head on the next recovery pass.
        if (Oldest(now) is not { Published: true, Checking: false } item ||
            now - item.Signalled < Recovery || Available(now, ref delay) is null) return;
        item.Checking = true;
        _ = Task.Run(async () =>
        {
            try
            {
                var found = await runtime.Authority!.UpdateAuthorityAsync(item.Coordinate.Instance, (row, _) =>
                {
                    if (row.OrdinaryWaits?.GetValueOrDefault(item.Id) is not { Request.Policy.Local: true } wait ||
                        wait.Request.Dispatch.Operation != item.Coordinate.Operation) return false;
                    row.SignalReservation();
                    return true;
                }, CancellationToken.None).ConfigureAwait(false);
                lock (gate)
                {
                    item.Checking = false;
                    if (found) item.Signalled = Now;
                    else if (item.Published) Remove(item);
                    Notify();
                }
                if (found) runtime.ContinuationWake?.SignalResource();
            }
            catch (Exception)
            {
                lock (gate) item.Checking = false;
                OrcaCoreDurableDiagnostics.RecordResource("local_wake_uncertain");
            }
        });
    }

    internal sealed class Visit(DurableLocalBudget owner) : IDisposable
    {
        private Request request = null!;
        private Lane? reserved;
        private TimeSpan? until;
        private bool confirmed;
        private bool transferred;
        private bool finished;
        internal LocalAdmissionDecision Decision { get; private set; } = null!;
        internal bool CanEnter => confirmed && !finished && !(owner.Now >= until);
        internal bool Entered { get; private set; }

        internal bool TryEnter()
        {
            if (Entered || !CanEnter) return false;
            Entered = true;
            return true;
        }

        internal void Select(Guid id, PhysicalDispatch dispatch, string? workload)
        {
            AdmissionSnapshot snapshot;
            var profile = owner.Profile;
            var delay = Recovery;
            void Block(OrdinaryBlock reason) =>
                Decision = new(dispatch.Id, reason, delay, request.Order);
            lock (owner.gate)
            {
                var now = owner.Now;
                if (!owner.waiting.TryGetValue(id, out var existing))
                {
                    request = new(id, dispatch.Grant.Instance, dispatch.Operation, workload, ++owner.sequence, now);
                    request.Node = owner.queue.AddLast(request);
                    owner.Index(request);
                }
                else request = existing;
                request.Published = false;
                request.Signalled = null;
                if (owner.ClassFull(request)) { Block(OrdinaryBlock.Class); return; }
                if (request.Review > now)
                {
                    delay = Earlier(delay, request.Review - now);
                    Block(OrdinaryBlock.Policy);
                    return;
                }
                if (owner.Available(now, ref delay) is not { } lane)
                {
                    Block(owner.active >= profile.Ceiling ? OrdinaryBlock.Capacity : OrdinaryBlock.Window);
                    return;
                }
                if (owner.Oldest(now) != request) { Block(OrdinaryBlock.Predecessor); return; }
                if (profile.Custom is null) { Reserve(dispatch.Id, lane); return; }
                var demand = profile.Classes.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
                foreach (var item in owner.queue)
                    if (item.Class is { } key) demand[key]++;
                snapshot = new(profile.Name, workload, now - request.Since, profile.Ceiling - owner.active,
                    new ReadOnlyDictionary<string, int>(demand), now, owner.revision);
            }

            AdmissionDecision? decision;
            try { decision = profile.Custom.Policy.Evaluate(snapshot); }
            catch (Exception) { decision = null; }
            var duration = decision switch
            {
                AdmissionDecision.Eligible ready => ready.ValidFor,
                AdmissionDecision.DeferFor later => later.Delay,
                AdmissionDecision.WaitForChange watch when (int)watch.Change is > 0 and <= 3 => watch.ReviewAfter,
                _ => TimeSpan.Zero
            };
            var fault = duration <= TimeSpan.Zero || duration >= TimeSpan.MaxValue - snapshot.DecisionTime;
            var end = snapshot.DecisionTime + (fault ? TimeSpan.FromSeconds(1) : duration);
            lock (owner.gate)
            {
                var now = owner.Now;
                if (owner.revision != snapshot.Revision || now >= end || owner.Oldest(now) != request ||
                    owner.Available(now, ref delay) is not { } lane)
                {
                    delay = TimeSpan.Zero;
                    Block(OrdinaryBlock.Visit);
                    return;
                }
                if (!fault && decision is AdmissionDecision.Eligible)
                {
                    until = end;
                    Reserve(dispatch.Id, lane);
                    return;
                }
                request.Review = end;
                request.Watch = !fault && decision is AdmissionDecision.WaitForChange watch ? watch.Change : 0;
                delay = Earlier(delay, end - now);
                Block(OrdinaryBlock.Policy);
            }
            if (fault) OrcaCoreDurableDiagnostics.RecordResource("local_policy_fault");
        }

        private void Reserve(Guid dispatch, Lane lane)
        {
            owner.Remove(request);
            owner.provisional.Add(request.Coordinate);
            owner.active++;
            lane.Active++;
            if (owner.Profile.Rate is { } rate)
            {
                lane.Reserved++;
                if (rate.PerLane) owner.rotation = (owner.rotation + 1) % owner.Profile.Ceiling!.Value;
            }
            if (request.Class is { } key) owner.classes[key] = owner.classes.GetValueOrDefault(key) + 1;
            owner.Change(AdmissionChange.Capacity);
            reserved = lane;
            Decision = new(dispatch, null, Recovery, request.Order);
            owner.Notify();
        }

        // Called at the reply boundary, before any subsequent asynchronous work.
        internal void Confirm(bool parked)
        {
            lock (owner.gate)
            {
                if (finished || confirmed) return;
                if (parked)
                {
                    if (reserved is not null) Release();
                    if (request.Node?.List is null)
                    {
                        var next = owner.queue.First;
                        while (next is not null && next.Value.Order < request.Order) next = next.Next;
                        request.Node = next is null ? owner.queue.AddLast(request) : owner.queue.AddBefore(next, request);
                        owner.Index(request);
                    }
                    request.Published = true;
                    finished = true;
                    owner.Notify();
                    return;
                }

                if (reserved is null) throw new InvalidOperationException("Missing local dispatch reservation.");
                confirmed = true;
                owner.provisional.Remove(request.Coordinate);
                if (owner.Profile.Rate is not null)
                {
                    reserved.Reserved--;
                    reserved.Starts.Enqueue(owner.Now);
                }
                owner.Change(AdmissionChange.Capacity);
                owner.Notify();
            }
        }

        private void Release()
        {
            if (reserved is null) owner.Remove(request);
            else
            {
                if (!confirmed && owner.Profile.Rate is not null) reserved.Reserved--;
                if (!confirmed) owner.provisional.Remove(request.Coordinate);
                if (request.Class is { } key) owner.classes[key]--;
                reserved.Active--;
                owner.active--;
                owner.Change(AdmissionChange.Capacity);
            }
        }

        private void Finish()
        {
            lock (owner.gate)
            {
                if (finished) return;
                finished = true;
                Release();
                owner.Notify();
            }
        }

        public void Dispose()
        {
            if (request is not null && !transferred) Finish();
        }

        internal void RetainUntil(Task body)
        {
            transferred = true;
            owner.Runtime.RetainPhysical(ReturnAsync(body));
        }

        private async Task ReturnAsync(Task body)
        {
            try { await body.ConfigureAwait(false); }
            finally { Finish(); }
        }

        internal void Uncertain(ProviderCommitBatch batch)
        {
            transferred = true;
            owner.Runtime.RetainPhysical(Task.Run(() => ReconcileAsync(batch)));
        }

        private async Task ReconcileAsync(ProviderCommitBatch batch)
        {
            var dispatch = batch.Ordinary!.Dispatch;
            while (true)
            {
                try
                {
                    // The same authority lock orders this read after a committing
                    // writer. Absence alone cannot reject an in-flight write until
                    // its owner has also been fenced.
                    var parked = false;
                    var resolved = await owner.Runtime.Authority!.UpdateAuthorityAsync(dispatch.Grant.Instance, (row, now) =>
                    {
                        if (row.ResolveOrdinary(batch))
                        {
                            row.WithdrawUnentered(dispatch, now);
                            return true;
                        }
                        if (row.Store != dispatch.Grant.Store || row.Activity.ContainsKey(dispatch.Id))
                            return (bool?)null;
                        if (row.OrdinaryWaits?.GetValueOrDefault(request.Id)?.Request == batch.Ordinary)
                        {
                            parked = true;
                            return true;
                        }
                        return !row.Owns(dispatch.Grant, now) ? false : null;
                    }, CancellationToken.None).ConfigureAwait(false);
                    if (resolved.HasValue)
                    {
                        if (resolved.Value) Confirm(parked);
                        Finish();
                        return;
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Shutdown can dispose the store after the drain budget. Never
                    // make a tentative debit available to a still-live caller.
                    OrcaCoreDurableDiagnostics.RecordResource("local_confirmation_abandoned");
                    return;
                }
                catch (Exception) { OrcaCoreDurableDiagnostics.RecordResource("local_confirmation_uncertain"); }
                await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            }
        }
    }

    private ExecutionResourceProfile Profile => profile;
    private DurableCommandRuntime Runtime => runtime;
}
