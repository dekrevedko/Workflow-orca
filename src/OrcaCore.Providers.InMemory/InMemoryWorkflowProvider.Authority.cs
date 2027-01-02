using OrcaCore.Abstractions.Providers;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Providers.InMemory;

internal sealed partial class InMemoryWorkflowProvider : IOrdinaryAdmissionStore
{
    private readonly Guid incarnation = Guid.CreateVersion7();
    private readonly Dictionary<Guid, InstanceAuthority> authorities = [];
    private readonly Dictionary<string, OrdinaryBudget> ordinaryBudgets = new(StringComparer.Ordinal);

    internal ValueTask<ResourceGovernanceAppendResult> WithGovernanceFence(GovernanceFence fence,
        Func<bool, ResourceGovernanceAppendResult> operation)
    {
        lock (gate)
        {
            if (fence.ExpectedHead is { } head &&
                !WithCurrentWorkflowHead(head.Instance, head.Version, static current => current))
                return ValueTask.FromResult(operation(false));
            var now = ClaimNow();
            var rows = fence.Keys.Select(key => authorities.GetValueOrDefault(key)
                ?? new InstanceAuthority { Instance = key, Store = incarnation }).ToArray();
            if (!rows.All(row => fence.Allows(row, now))) return ValueTask.FromResult(operation(false));
            var committed = operation(true);
            if (committed is ResourceGovernanceAppendResult.Committed)
                foreach (var row in rows) fence.Signal(row);
            return ValueTask.FromResult(committed);
        }
    }

    public ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ClaimNow());
    }

    public ValueTask<T> UpdateAuthorityAsync<T>(Guid instance, Func<InstanceAuthority, DateTimeOffset, T> apply,
        CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (!authorities.TryGetValue(instance, out var row))
                authorities[instance] = row = new InstanceAuthority { Instance = instance, Store = incarnation };
            var result = apply(row, ClaimNow());
            WakeHeads(row);
            return ValueTask.FromResult(result);
        }
    }

    private IEnumerable<OrdinaryWait> Heads(byte[] key) =>
        authorities.Values.Where(row => row.OrdinaryWaits is not null)
            .SelectMany(row => row.OrdinaryWaits!.Values)
            .Where(wait => wait.Request.Key.AsSpan().SequenceEqual(key))
            .GroupBy(wait => wait.Request.Policy.Class)
            .Select(group => group.MinBy(wait => wait.Sequence)!);

    private bool WakeHeads(InstanceAuthority? row)
    {
        if (row?.ReleasedResources is not { } keys) return false;
        var found = false;
        foreach (var request in keys)
            foreach (var head in Heads(request.Key))
            {
                found = true;
                if (head.Due > row.Floor)
                    authorities[head.Request.Dispatch.Grant.Instance].OrdinaryWaits![head.Id] = head with { Due = row.Floor };
            }
        row.ReleaseEffect!.NeedsWake = found;
        row.ClearWaitEffects();
        return true;
    }

    public ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var now = ClaimNow();
            return ValueTask.FromResult<IReadOnlyList<Guid>>(authorities.Values
                .Where(row => row.NextRecoveryAt <= now && (after is null || row.Instance.CompareTo(after.Value) > 0))
                .OrderBy(row => row.Instance)
                .Take(limit).Select(row => row.Instance).ToArray());
        }
    }
}
