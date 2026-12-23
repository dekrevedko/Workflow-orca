using System.Collections.ObjectModel;
using System.Diagnostics.Metrics;
using OrcaCore.Engine.Ephemeral.Diagnostics;
using OrcaCore.Hosting;

namespace OrcaCore.Engine.Ephemeral.Governance;

/// <summary>One host and key. A queued reservation consumes a provisional start until
/// the execution turn authorizes the dispatch or abandons it.</summary>
internal sealed class LocalResourceBudget(ExecutionResourceCatalog catalog, ExecutionResourceName name, TimeProvider clock)
{
    private readonly ExecutionResourceProfile profile = catalog.Profiles[name];
    private sealed class Request(string? workload, TimeSpan queued)
    {
        internal readonly string? Workload = workload;
        internal readonly TimeSpan Queued = queued;
        internal readonly TaskCompletionSource<GovernanceLease> Ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeSpan Review;
        internal AdmissionChange Watch;
    }

    private sealed class Lane
    {
        internal readonly Queue<TimeSpan> Starts = new();
        internal int Reserved;
        internal int Active;
    }

    private static readonly Counter<long> PolicyDiagnostics =
        OrcaCoreEphemeralDiagnostics.Meter.CreateCounter<long>("orcacore.execution_resource.policy_decisions");
    private readonly Lock gate = new();
    private readonly long origin = clock.GetTimestamp();
    private readonly LinkedList<Request> waiting = new();
    private readonly Dictionary<string, int> classes = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Lane> lanes = [];
    private readonly Lane shared = new();
    private int active;
    private int rotation;
    private long revision;
    private bool evaluating;
    private ITimer? timer;
    private TimeSpan Now => clock.GetElapsedTime(origin);

    internal bool TryAcquire(string? workload, out GovernanceLease lease)
    {
        lock (gate)
        {
            lease = GovernanceLease.Empty;
            if (profile.Custom is not null || waiting.Count != 0 ||
                workload is not null && classes.GetValueOrDefault(workload) >= profile.Classes[workload])
                return false;
            TimeSpan? due = null;
            var now = Now;
            if (Available(now, ref due) is not { } lane) return false;
            var node = waiting.AddLast(new Request(workload, now));
            Reserve(node, lane);
            lease = node.Value.Ready.Task.GetAwaiter().GetResult();
            return true;
        }
    }

    internal Task<GovernanceLease> AcquireAsync(string? workload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var item = new Request(workload, Now);
        LinkedListNode<Request> node;
        lock (gate)
        {
            node = waiting.AddLast(item);
            Changed(AdmissionChange.Demand);
        }
        return item.Ready.Task.IsCompleted ? item.Ready.Task : AwaitAsync(node, token);
    }

    private async Task<GovernanceLease> AwaitAsync(LinkedListNode<Request> node, CancellationToken token)
    {
        using var registration = token.Register(() =>
        {
            lock (gate)
            {
                if (node.List is null) return;
                waiting.Remove(node);
                node.Value.Ready.TrySetCanceled(token);
                Changed(AdmissionChange.Demand);
            }
        });
        return await node.Value.Ready.Task.ConfigureAwait(false);
    }

    private void Changed(AdmissionChange change)
    {
        revision++;
        if (profile.Custom is not null)
            foreach (var request in waiting)
                if ((request.Watch & change) != 0) request.Review = default;
        if (!evaluating) Select();
    }

    private static void Earlier(ref TimeSpan? due, TimeSpan candidate)
    {
        if (due is null || candidate < due) due = candidate;
    }

    private bool Fits(Lane lane, TimeSpan now, ref TimeSpan? due)
    {
        if (profile.Rate is not { } rate) return true;
        if (rate.PerLane && lane.Active > 0) return false;
        while (lane.Starts.TryPeek(out var first) && now - first >= rate.Interval)
            lane.Starts.Dequeue();
        if (lane.Starts.Count + lane.Reserved < rate.Count) return true;
        if (lane.Starts.TryPeek(out var start))
            Earlier(ref due, start > TimeSpan.MaxValue - rate.Interval ? TimeSpan.MaxValue : start + rate.Interval);
        return false;
    }

    private Lane? Available(TimeSpan now, ref TimeSpan? due)
    {
        if (active >= profile.Ceiling) return null;
        if (profile.Rate is not { PerLane: true }) return Fits(shared, now, ref due) ? shared : null;
        var count = profile.Ceiling!.Value;
        for (int i = 0; i < count; i++)
        {
            var index = (int)(((long)rotation + i) % count);
            if (!lanes.TryGetValue(index, out var lane)) lanes[index] = lane = new();
            if (!Fits(lane, now, ref due)) continue;
            rotation = index;
            return lane;
        }
        return null;
    }

    private void Select()
    {
        // Called under gate. All task completions run continuations asynchronously.
        timer?.Dispose();
        timer = null;
        while (waiting.Count > 0)
        {
            var now = Now;
            TimeSpan? due = null;
            var lane = Available(now, ref due);
            var node = waiting.First;
            while (lane is not null && node is not null)
            {
                var item = node.Value;
                if (item.Workload is { } key && classes.GetValueOrDefault(key) >= profile.Classes[key])
                {
                    node = node.Next;
                    continue;
                }
                if (item.Review <= now) break;
                Earlier(ref due, item.Review);
                node = node.Next;
            }
            if (node is null || lane is null)
            {
                if (due.HasValue)
                {
                    var delay = due.Value - Now;
                    // Round up sub-millisecond boundaries. Timer queues can fire early.
                    delay = TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(delay.TotalMilliseconds), 1, 86400000));
                    timer = clock.CreateTimer(_ =>
                    {
                        lock (gate) Changed(AdmissionChange.Capacity);
                    }, null, delay, Timeout.InfiniteTimeSpan);
                }
                return;
            }
            if (profile.Custom is null)
            {
                Reserve(node, lane);
                continue;
            }

            var demand = profile.Classes.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);
            foreach (var request in waiting)
                if (request.Workload is { } key) demand[key]++;
            var snapshot = new AdmissionSnapshot(profile.Name, node.Value.Workload, now - node.Value.Queued,
                profile.Ceiling - active, new ReadOnlyDictionary<string, int>(demand), now, revision);
            evaluating = true;
            _ = Task.Run(() => Evaluate(node, lane, snapshot, due));
            return;
        }
    }

    private void Evaluate(LinkedListNode<Request> node, Lane lane, AdmissionSnapshot snapshot, TimeSpan? earlierReview)
    {
        AdmissionDecision? decision;
        try { decision = profile.Custom!.Policy.Evaluate(snapshot); }
        catch (Exception) { decision = null; }

        var duration = decision switch
        {
            AdmissionDecision.Eligible d => d.ValidFor,
            AdmissionDecision.DeferFor d => d.Delay,
            AdmissionDecision.WaitForChange d when (int)d.Change is > 0 and <= 3
                => d.ReviewAfter,
            _ => TimeSpan.Zero
        };
        var fault = duration <= TimeSpan.Zero || duration >= TimeSpan.MaxValue - snapshot.DecisionTime;
        var until = snapshot.DecisionTime + (fault ? TimeSpan.FromSeconds(1) : duration);
        string outcome;
        lock (gate)
        {
            evaluating = false;
            // While the callback ran, an older deferred request may have become
            // eligible without a demand or capacity mutation.
            if (revision != snapshot.Revision || Now >= earlierReview || Now >= until)
                outcome = "stale";
            else if (!fault && decision is AdmissionDecision.Eligible)
            {
                Reserve(node, lane, until);
                outcome = "eligible";
            }
            else
            {
                node.Value.Review = until;
                node.Value.Watch = !fault && decision is AdmissionDecision.WaitForChange change ? change.Change : 0;
                outcome = fault ? "fault" : "deferred";
            }
            Select();
        }
        PolicyDiagnostics.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
    }

    private void Reserve(LinkedListNode<Request> node, Lane lane, TimeSpan? validUntil = null)
    {
        waiting.Remove(node);
        var workload = node.Value.Workload;
        active++;
        lane.Active++;
        if (profile.Rate is { PerLane: true }) rotation = (rotation + 1) % profile.Ceiling!.Value;
        if (profile.Rate is not null) lane.Reserved++;
        if (workload is not null) classes[workload] = classes.GetValueOrDefault(workload) + 1;
        revision++;
        if (profile.Custom is not null)
            foreach (var request in waiting)
                if (request.Watch != 0) request.Review = default;

        var charged = false;
        bool Authorize()
        {
            lock (gate)
            {
                if (Now >= validUntil) return false;
                if (charged || profile.Rate is null) return true;
                charged = true;
                lane.Reserved--;
                lane.Starts.Enqueue(Now);
                Changed(AdmissionChange.Capacity);
                return true;
            }
        }
        void Return()
        {
            lock (gate)
            {
                if (!charged && profile.Rate is not null) lane.Reserved--;
                if (workload is not null) classes[workload]--;
                lane.Active--;
                active--;
                Changed(AdmissionChange.Capacity);
            }
        }
        node.Value.Ready.SetResult(new GovernanceLease(Return, Authorize));
    }
}
