using System.Runtime.ExceptionServices;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Outbox;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableContinuationPump
{
    // Both pools are shared with concurrent one-shot callers. Acquisition is
    // non-blocking even for a configured capacity near int.MaxValue.
    private sealed class Capacity(int capacity)
    {
        private readonly int maximum = capacity;
        private int remaining = capacity;
        internal int Available => Volatile.Read(ref remaining);

        internal int Reserve(int requested)
        {
            while (requested > 0)
            {
                var free = Available;
                if (free == 0) return 0;
                var count = Math.Min(free, requested);
                if (Interlocked.CompareExchange(ref remaining, free - count, free) == free) return count;
            }
            return 0;
        }

        internal void Release(int count = 1)
        {
            if (count != 0 && (uint)Interlocked.Add(ref remaining, count) > (uint)maximum)
                throw new InvalidOperationException("Continuation capacity returned twice.");
        }
    }

    private sealed record Visit(Task<int> Completion, bool Recovery = false)
    {
        internal bool RescanOnCompletion { get; set; }
    }
    internal int AvailableWorkers => workers.Available;
    internal int AvailableExtras => extras.Available;

    public async Task<int> PumpOnceAsync(OutboxClaimRequest request, CancellationToken cancellationToken,
        CancellationToken admissionToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxCount);
        if (request.LeaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(OutboxClaimRequest.LeaseDuration));
        var active = new Dictionary<Guid, Visit>();
        List<Exception> errors = [];
        try
        {
            await StartClaimsAsync(request, active, admissionToken, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) { errors.Add(error); }
        var processed = 0;
        foreach (var visit in active.Values)
        {
            try { processed += await visit.Completion.ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }
        }
        ThrowFailures(errors);
        return processed;
    }

    private static void ThrowFailures(List<Exception> errors)
    {
        if (errors.Count == 1) ExceptionDispatchInfo.Throw(errors[0]);
        if (errors.Count > 1) throw new AggregateException("Unable to process all continuations.", errors);
    }

    private static bool ValidReply(IReadOnlyList<OutboxWrite> rows, OutboxClaimRequest request)
    {
        if (rows.Count > request.MaxCount) return false;
        HashSet<OutboxRecordId> ids = [];
        Dictionary<Guid, int> keys = [];
        foreach (var row in rows)
        {
            if (row is null || row.Kind != OutboxKinds.Continue || row.DispatchAttempt <= 0 ||
                row.OutboxRecordId.Value == Guid.Empty || !ids.Add(row.OutboxRecordId) ||
                row.WorkerInstanceId == Guid.Empty || row.ClaimedStreamId == Guid.Empty ||
                row.WorkerWriterKey is not null ||
                (row.WorkerInstanceId is { } target && row.ClaimedStreamId is { } stream && stream != target))
                return false;
            if (request.Grouping is not { } budget)
            {
                if (request.Capabilities is not null && row.WorkerInstanceId is null && row.ClaimedStreamId is null)
                    return false;
                continue;
            }
            if (row.ClaimedStreamId is not { } key) return false;
            // Zero denotes a legacy singleton, which cannot participate in any group.
            if (!keys.TryAdd(key, row.WorkerInstanceId is null ? 0 : 1))
            {
                if (row.WorkerInstanceId is null || keys[key] == 0 || keys[key] >= budget.PerInstance) return false;
                keys[key]++;
            }
        }
        return request.Grouping is not { } group ||
            (keys.Count <= group.Workers && rows.Count - keys.Count <= group.Extras);
    }

    private async Task<bool> StartClaimsAsync(OutboxClaimRequest request, Dictionary<Guid, Visit> active,
        CancellationToken stop, CancellationToken drain)
    {
        drain.ThrowIfCancellationRequested();
        if (stop.IsCancellationRequested) return false;
        var limit = Math.Min(request.MaxCount, limits.ContinuationMaxRecordsPerClaim);
        var reserved = workers.Reserve(Math.Min(limit, maxDegreeOfParallelism - active.Count));
        if (reserved == 0) return false;
        var additional = 0;
        try
        {
            var grant = runtime.Capabilities;
            using var settlement = new WorkerSettlement(grant);
            if (stop.IsCancellationRequested) return false;
            ContinuationClaimBudget? budget = null;
            if (grant is not null && outboxStore is IGroupedContinuationClaims)
            {
                var k = limits.ContinuationMaxRecordsPerInstance;
                additional = extras.Reserve((int)Math.Min(limit - 1, (long)reserved * (k - 1)));
                budget = new(reserved, additional, k);
            }
            // additional is already bounded by r * (K - 1) and W + E fits in an int.
            var read = request with
            {
                MaxCount = Math.Min(limit, reserved + additional),
                KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
                Capabilities = grant,
                Grouping = budget
            };
            var records = await outboxStore.ClaimAsync(read, drain).ConfigureAwait(false)
                ?? throw new InvalidDataException("Continuation provider returned no result.");
            if (records.Count == 0) return false;
            if (!ValidReply(records, read))
            {
                var fault = new InvalidDataException("Continuation provider returned an invalid claim batch.");
                var known = records.Where(r => r is not null && r.DispatchAttempt > 0)
                    .DistinctBy(r => (r.OutboxRecordId, r.DispatchAttempt));
                try { await OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, known).ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException(fault, cleanup); }
                throw fault;
            }

            var groups = new Dictionary<InstanceId, List<OutboxWrite>>();
            List<Exception> errors = [];
            var duplicate = false;
            foreach (var record in records)
            {
                try
                {
                    if (!stop.IsCancellationRequested)
                    {
                        drain.ThrowIfCancellationRequested();
                        var id = await PrepareAsync(record, drain).ConfigureAwait(false);
                        if (id is null) continue;
                        if (!active.ContainsKey(id.Value))
                        {
                            if (!groups.TryGetValue(id, out var group))
                            {
                                groups.Add(id, [record]);
                                continue;
                            }
                            if (budget is not null)
                            {
                                group.Add(record);
                                continue;
                            }
                            duplicate = true;
                        }
                    }
                }
                catch (Exception error) { errors.Add(error); }
                await ReleaseAsync([record]).ConfigureAwait(false);
            }

            var refill = groups.Count > 0 && (groups.Count == reserved || duplicate);
            var heldExtras = groups.Values.Sum(group => group.Count - 1);
            workers.Release(reserved - groups.Count);
            extras.Release(additional - heldExtras);
            reserved = groups.Count;
            additional = heldExtras;
            var mode = groups.Count + active.Count > 1 ? DurableDriveMode.RequiredShared : DurableDriveMode.Required;
            foreach (var (id, deliveries) in groups)
            {
                if (!stop.IsCancellationRequested && !drain.IsCancellationRequested)
                {
                    try
                    {
                        // Task.Run captures the worker's settlement context and keeps
                        // synchronous step prefixes off the scheduling thread.
                        var task = Task.Run(() => RunClaimAsync(id, deliveries, mode, stop, drain), CancellationToken.None);
                        reserved--;
                        additional -= deliveries.Count - 1;
                        active.Add(id.Value, new(task));
                        continue;
                    }
                    catch (TaskSchedulerException error) { errors.Add(error); }
                }
                await ReleaseAsync(deliveries).ConfigureAwait(false);
            }
            ThrowFailures(errors);
            drain.ThrowIfCancellationRequested();
            return refill;

            async Task ReleaseAsync(List<OutboxWrite> rows)
            {
                try { await OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, rows).ConfigureAwait(false); }
                catch (Exception failure) { errors.Add(failure); }
            }
        }
        finally
        {
            extras.Release(additional);
            workers.Release(reserved);
        }
    }

    private async Task<int> RunClaimAsync(InstanceId id, List<OutboxWrite> claims, DurableDriveMode mode,
        CancellationToken stop, CancellationToken drain)
    {
        try
        {
            if (!stop.IsCancellationRequested && !drain.IsCancellationRequested)
            {
                try { return await AdvanceAsync(id, claims, mode, stop, drain).ConfigureAwait(false); }
                catch (Exception error)
                {
                    try { await OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, claims).ConfigureAwait(false); }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                    throw;
                }
            }
            await OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, claims).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            extras.Release(claims.Count - 1);
            workers.Release();
        }
    }

    private async Task<(Guid? Cursor, bool Full)> StartRecoveryAsync(int limit, Guid? cursor,
        Dictionary<Guid, Visit> active, bool resourceScan, CancellationToken stop, CancellationToken drain)
    {
        if (processor.Runtime.Authority is not { } authority || stop.IsCancellationRequested) return (cursor, false);
        var reserved = workers.Reserve(Math.Min(limit, maxDegreeOfParallelism - active.Count));
        if (reserved == 0) return (cursor, false);
        try
        {
            ValueTask<IReadOnlyList<Guid>> DiscoverAsync(Guid? after)
            {
                if (runtime.Capabilities is not { } capabilities)
                    return authority.DiscoverExpiredAsync(reserved, stop, after);
                var selection = authority as IWorkerRecoverySelection ?? processor.EventStore as IWorkerRecoverySelection
                    ?? throw new InvalidOperationException("The provider does not support eligible owner recovery.");
                return selection.DiscoverEligibleAsync(capabilities, reserved, stop, after);
            }

            var candidates = await DiscoverAsync(cursor).ConfigureAwait(false);
            if (!resourceScan && candidates.Count == 0 && cursor.HasValue)
            {
                cursor = null;
                candidates = await DiscoverAsync(null).ConfigureAwait(false);
            }
            var full = candidates.Count == reserved;
            foreach (var id in candidates)
            {
                if (reserved == 0 || stop.IsCancellationRequested) break;
                cursor = id;
                if (active.TryGetValue(id, out var prior))
                {
                    // The original owner may have released the stream just before
                    // its visit returned. Never dispatch it concurrently.
                    if (resourceScan) prior.RescanOnCompletion = true;
                    continue;
                }
                active.Add(id, new(Task.Run(async () =>
                {
                    try
                    {
                        if (!stop.IsCancellationRequested)
                            await runtime.DriveVisitAsync(InstanceId.Parse(id.ToString()), DurableDriveMode.RequiredShared,
                                new DurableDriveFailureCursor(), stop, drain).ConfigureAwait(false);
                        return 0;
                    }
                    finally { workers.Release(); }
                }, CancellationToken.None), Recovery: true));
                reserved--;
            }
            return (cursor, full);
        }
        finally
        {
            if (reserved != 0) workers.Release(reserved);
        }
    }
}
