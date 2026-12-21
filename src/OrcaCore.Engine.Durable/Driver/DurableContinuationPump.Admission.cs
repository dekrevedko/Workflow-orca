using System.Runtime.ExceptionServices;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Outbox;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableContinuationPump
{
    // One reader owns each active set. The semaphore also covers concurrent
    // one-shot callers and the recovery-only certification loop on this pump.
    private sealed record Visit(Task<int> Completion, bool Recovery = false);

    private int Reserve(int requested)
    {
        var reserved = 0;
        while (reserved < requested && workers.Wait(0)) reserved++;
        return reserved;
    }

    internal int AvailableWorkers => workers.CurrentCount;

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

    private async Task StartClaimsAsync(OutboxClaimRequest request, Dictionary<Guid, Visit> active,
        CancellationToken stop, CancellationToken drain)
    {
        drain.ThrowIfCancellationRequested();
        if (stop.IsCancellationRequested) return;
        var reserved = Reserve(Math.Min(request.MaxCount, maxDegreeOfParallelism - active.Count));
        if (reserved == 0) return;
        try
        {
            var grant = runtime.Capabilities;
            using var settlement = new WorkerSettlement(grant);
            if (stop.IsCancellationRequested) return;
            var records = await outboxStore.ClaimAsync(request with
            {
                MaxCount = reserved,
                KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
                Capabilities = grant
            }, drain).ConfigureAwait(false);
            if (records.Count == 0) return;

            var groups = new Dictionary<InstanceId, List<OutboxWrite>>();
            List<Exception> errors = [];
            if (records.Count > reserved)
            {
                await OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, records).ConfigureAwait(false);
                throw new InvalidDataException("Continuation provider exceeded the reserved claim count.");
            }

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
                            if (!groups.TryGetValue(id, out var group)) groups.Add(id, group = []);
                            group.Add(record);
                            continue;
                        }
                    }
                }
                catch (Exception error) { errors.Add(error); }
                // The older delivery may still be in flight. Release only this attempt.
                try { await OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, [record]).ConfigureAwait(false); }
                catch (Exception failure) { errors.Add(failure); }
            }

            var mode = groups.Count + active.Count > 1 ? DurableDriveMode.RequiredShared : DurableDriveMode.Required;
            foreach (var (id, deliveries) in groups)
            {
                // Task.Run prevents a synchronous user prefix from blocking admission.
                // It captures the original WorkerSettlement, including its incarnation.
                active.Add(id.Value, new(Task.Run(() => RunClaimAsync(id, deliveries, mode, stop, drain),
                    CancellationToken.None)));
                reserved--;
            }
            ThrowFailures(errors);
        }
        finally
        {
            if (reserved != 0) workers.Release(reserved);
        }
    }

    private async Task<int> RunClaimAsync(InstanceId id, List<OutboxWrite> claims, DurableDriveMode mode,
        CancellationToken stop, CancellationToken drain)
    {
        try
        {
            if (!stop.IsCancellationRequested)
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
        finally { workers.Release(); }
    }

    private async Task<Guid?> StartRecoveryAsync(int limit, Guid? cursor, Dictionary<Guid, Visit> active,
        CancellationToken stop, CancellationToken drain)
    {
        if (processor.Runtime.Authority is not { } authority || stop.IsCancellationRequested) return cursor;
        var reserved = Reserve(Math.Min(limit, maxDegreeOfParallelism - active.Count));
        if (reserved == 0) return cursor;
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
            if (candidates.Count == 0 && cursor.HasValue)
            {
                cursor = null;
                candidates = await DiscoverAsync(null).ConfigureAwait(false);
            }
            foreach (var id in candidates)
            {
                if (reserved == 0 || stop.IsCancellationRequested) break;
                cursor = id;
                if (active.ContainsKey(id)) continue;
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
            return cursor;
        }
        finally
        {
            if (reserved != 0) workers.Release(reserved);
        }
    }
}
