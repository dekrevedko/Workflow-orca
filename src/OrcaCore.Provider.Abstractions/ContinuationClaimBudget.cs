namespace OrcaCore.Abstractions.Providers;

// Only the resolved store can opt in. Decorators must explicitly preserve selection,
// authoritative stream identity and conditional settlement to forward this capability.
internal interface IGroupedContinuationClaims;

internal sealed record ContinuationClaimBudget(int Workers, int Extras, int PerInstance)
{
    internal void Validate(OutboxClaimRequest request)
    {
        if (request.Capabilities is not { } worker || worker.Incarnation == Guid.Empty ||
            request.KindSelector?.Include is not { Count: 1 } kinds || !kinds.Contains(OutboxKinds.Continue) ||
            request.RecipientHostId.HasValue || request.LeaseDuration <= TimeSpan.Zero ||
            Workers <= 0 || PerInstance <= 0 || Extras < 0 || Extras >= request.MaxCount ||
            request.MaxCount < Workers || request.MaxCount > (long)Workers + Extras ||
            request.MaxCount > (long)Workers * PerInstance ||
            Extras > (long)Workers * (PerInstance - 1))
            throw new ArgumentException("Invalid worker continuation claim or reservation.", nameof(request));
    }

    // Input is eligible, ordered by turn then record ID and protected by the provider gate.
    // Retain references to actual candidates only. No allocation or loop scales with a
    // configured limit in the absence of rows. A legacy head never shares its visit.
    internal List<T> Select<T>(IEnumerable<T> eligible, Func<T, Guid> streamId,
        Func<T, OutboxWrite> write, int maxCount)
    {
        Dictionary<Guid, List<T>?> groups = [];
        List<T> result = [];
        foreach (var item in eligible)
        {
            var key = streamId(item);
            var target = write(item).WorkerInstanceId;
            if (target.HasValue && target != key) continue;
            if (groups.TryGetValue(key, out var extras))
            {
                if (target.HasValue && extras is not null && extras.Count < PerInstance - 1 && extras.Count < Extras)
                    extras.Add(item);
                continue;
            }

            if (groups.Count == Workers) continue;
            groups.Add(key, target.HasValue && Extras > 0 ? [] : null);
            result.Add(item);
            if (result.Count == maxCount || (result.Count == Workers && Extras == 0)) break;
        }

        // Queue in head order and rotate keys that have another eligible record.
        var remaining = Math.Min(Extras, maxCount - result.Count);
        if (remaining == 0) return result;
        Queue<(List<T> Rows, int Index)> round = [];
        foreach (var head in result)
            if (groups[streamId(head)] is { Count: > 0 } rows)
                round.Enqueue((rows, 0));
        while (remaining-- > 0 && round.TryDequeue(out var entry))
        {
            result.Add(entry.Rows[entry.Index]);
            if (entry.Index + 1 < entry.Rows.Count) round.Enqueue((entry.Rows, entry.Index + 1));
        }
        return result;
    }
}
