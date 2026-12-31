using System.Threading.Channels;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Driver;

/// <summary>A hint to rescan storage. No key, work or authority travels here.</summary>
internal sealed class DurableContinuationWake
{
    private readonly Channel<byte> pending = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite, AllowSynchronousContinuations = false
    });

    private int resource;
    private int continuation;
    private readonly Lock gate = new();
    private readonly SortedSet<DateTimeOffset> due = [];
    private ITimer? timer;
    private TimeProvider? clock;

    internal void SignalResource()
    {
        Interlocked.Exchange(ref resource, 1);
        pending.Writer.TryWrite(0);
    }

    internal bool ConsumeResource() => Interlocked.Exchange(ref resource, 0) != 0;

    internal void ScheduleResource(TimeSpan delay)
    {
        lock (gate)
        {
            // Store and host clocks need not agree. Only elapsed time is local.
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            due.Add(delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay);
            // The durable index remains authoritative beyond this local hint page.
            if (due.Count > 256) due.Remove(due.Max);
            Arm();
        }
    }

    internal void Start(TimeProvider provider)
    {
        lock (gate)
        {
            clock = provider;
            timer = provider.CreateTimer(_ => { lock (gate) Arm(); }, null,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Arm();
        }
    }

    internal void Stop()
    {
        lock (gate)
        {
            timer?.Dispose();
            timer = null;
        }
    }

    private void Arm()
    {
        if (timer is null || due.Count == 0) return;
        var now = clock!.GetUtcNow();
        if (due.Min <= now)
        {
            while (due.Count != 0 && due.Min <= now) due.Remove(due.Min);
            SignalResource();
        }
        if (due.Count != 0)
            timer.Change(TimeSpan.FromMilliseconds(Math.Clamp((due.Min - now).TotalMilliseconds, 1, 86400000)),
                Timeout.InfiniteTimeSpan);
    }

    internal void Signal()
    {
        Interlocked.Exchange(ref continuation, 1);
        pending.Writer.TryWrite(0);
    }
    internal Task WaitAsync(CancellationToken token) => pending.Reader.WaitToReadAsync(token).AsTask();
    internal bool TryConsume() => pending.Reader.TryRead(out _) && Interlocked.Exchange(ref continuation, 0) != 0;
}

internal sealed partial class DurableContinuationPump
{
    // The independent recovery probe uses the same selection and permit lifecycle as the host.
    internal Task RecoverExpiredAsync(int limit, TimeSpan interval, Action<Exception> report,
        CancellationToken stop, CancellationToken drain) =>
        RunSchedulerAsync(limit, interval, null, default, null, null, async action =>
        {
            try { await action().ConfigureAwait(false); }
            catch (Exception error) when (!stop.IsCancellationRequested) { report(error); }
        }, report, stop, drain);

    internal async Task RunSchedulerAsync(int limit, TimeSpan recoveryInterval, TimeSpan? pollInterval,
        TimeSpan lease, DurableContinuationWake? wake, Func<Task>? sweep, Func<Func<Task>, Task> guarded,
        Action<Exception> report, CancellationToken stop, CancellationToken drain,
        CancellationToken? cleanupDeadline = null)
    {
        // Bound the whole loop, including a provider returning a claim during
        // shutdown and its conditional release. An expired drain is not proof
        // of physical return and never authorizes releasing a worker permit.
        var loop = ScheduleAsync(limit, recoveryInterval, pollInterval, lease, wake, sweep, guarded, report, stop, drain);
        var deadline = cleanupDeadline ?? drain;
        try { await loop.WaitAsync(deadline).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            processor.Runtime.RetainPhysical(loop);
        }
    }

    private async Task ScheduleAsync(int limit, TimeSpan recoveryInterval, TimeSpan? pollInterval,
        TimeSpan lease, DurableContinuationWake? wake, Func<Task>? sweep, Func<Func<Task>, Task> guarded,
        Action<Exception> report, CancellationToken stop, CancellationToken drain)
    {
        var active = new Dictionary<Guid, Visit>();
        Guid? cursor = null;
        // A single coalesced wake can make more than one page eligible, including
        // instances behind the periodic recovery cursor. Give it one forward pass
        // without wrapping. Pulses during that pass share the next one.
        Guid? resourceCursor = null;
        var resourcePending = false;
        var ordinaryDue = pollInterval is not null;
        var sweepDue = ordinaryDue;
        var refillDue = false;
        var recoveryDue = false;
        var recoveryFirst = false;
        using var recoveryTimer = new PeriodicTimer(recoveryInterval, timeProvider);
        using var pollTimer = pollInterval is { } interval ? new PeriodicTimer(interval, timeProvider) : null;
        var recoveryTick = recoveryTimer.WaitForNextTickAsync(stop).AsTask();
        var pollTick = pollTimer?.WaitForNextTickAsync(stop).AsTask();
        wake?.Start(timeProvider);
        var pulse = wake?.WaitAsync(stop);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                // Check both clocks even when a producer is continuously waking us.
                if (recoveryTick.IsCompleted)
                {
                    await recoveryTick.ConfigureAwait(false);
                    recoveryTick = recoveryTimer.WaitForNextTickAsync(stop).AsTask();
                    recoveryDue = true;
                }
                if (pollTick is { IsCompleted: true })
                {
                    await pollTick.ConfigureAwait(false);
                    pollTick = pollTimer!.WaitForNextTickAsync(stop).AsTask();
                    ordinaryDue = sweepDue = true;
                }

                if (sweepDue)
                {
                    sweepDue = false;
                    if (sweep is not null) await guarded(sweep).ConfigureAwait(false);
                }

                var finished = active.Where(pair => pair.Value.Completion.IsCompleted).ToArray();
                if (finished.Length > 0)
                {
                    // A speculative read may use untouched slots, never a slot returned
                    // without progress. Ticks and hints are independent of that credit.
                    refillDue = false;
                    List<Exception> errors = [];
                    foreach (var (key, visit) in finished)
                    {
                        active.Remove(key);
                        resourcePending |= visit.RescanOnCompletion;
                        try
                        {
                            // Only a successful settlement or a returned recovery slot
                            // can request refill. A busy prefix waits for a normal scan.
                            var count = await visit.Completion.ConfigureAwait(false);
                            if (pollTimer is not null && (count > 0 || visit.Recovery)) ordinaryDue = true;
                        }
                        catch (Exception failure) { errors.Add(failure); }
                    }
                    if (errors.Count != 0)
                        await guarded(() => { ThrowFailures(errors); return Task.CompletedTask; }).ConfigureAwait(false);
                }

                if (stop.IsCancellationRequested) break;
                var room = active.Count < maxDegreeOfParallelism;
                if (room && pulse is { IsCompleted: true })
                {
                    await pulse.ConfigureAwait(false);
                    ordinaryDue |= wake!.TryConsume();
                    resourcePending |= wake.ConsumeResource();
                    pulse = wake.WaitAsync(stop);
                }

                var claimsDue = ordinaryDue || refillDue;
                var resourceScan = resourcePending || resourceCursor.HasValue;
                var scanDue = recoveryDue || resourceScan;
                if (room && (claimsDue || scanDue))
                {
                    // Alternate when both sources are due, including with one slot.
                    // Leave room for the other source in a shared multi-slot turn.
                    var batch = scanDue && claimsDue
                        ? Math.Min(limit, Math.Max(1, (maxDegreeOfParallelism - active.Count) / 2)) : limit;
                    if (scanDue && (recoveryFirst || !claimsDue))
                    {
                        recoveryFirst = false;
                        if (resourceScan && !recoveryDue)
                        {
                            var after = resourceCursor;
                            if (!after.HasValue) resourcePending = false;
                            resourceCursor = null;
                            await guarded(async () =>
                            {
                                var page = await StartRecoveryAsync(batch, after, active, true, stop, drain)
                                    .ConfigureAwait(false);
                                if (page.Full) resourceCursor = page.Cursor;
                            }).ConfigureAwait(false);
                        }
                        else
                        {
                            recoveryDue = false;
                            await guarded(async () =>
                            {
                                (cursor, _) = await StartRecoveryAsync(batch, cursor, active, false, stop, drain)
                                    .ConfigureAwait(false);
                            }).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        ordinaryDue = refillDue = false;
                        recoveryFirst = true;
                        await guarded(async () =>
                        {
                            var refill = await StartClaimsAsync(new OutboxClaimRequest(batch, timeProvider.GetUtcNow(), lease),
                                active, stop, drain).ConfigureAwait(false);
                            refillDue = refill && active.Count < maxDegreeOfParallelism;
                        }).ConfigureAwait(false);
                    }
                    continue;
                }

                var waiting = new List<Task>(active.Count + 3) { recoveryTick };
                if (pollTick is not null) waiting.Add(pollTick);
                // Keep a single pending rescan while full without consuming a flood of pulses.
                if (room && pulse is not null) waiting.Add(pulse);
                waiting.AddRange(active.Values.Select(item => item.Completion));
                await Task.WhenAny(waiting).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            wake?.Stop();
            // Visits own their original attempts and hold their permits through
            // cleanup. Observe siblings independently, even if one never returns.
            await Task.WhenAll(active.Values.Select(ObserveAsync)).ConfigureAwait(false);
        }

        async Task ObserveAsync(Visit visit)
        {
            try { await visit.Completion.ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) { report(error); }
        }
    }
}
