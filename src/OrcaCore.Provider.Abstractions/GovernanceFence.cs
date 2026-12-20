using System.Data.Common;

namespace OrcaCore.Abstractions.Providers;

// Capture the command scope once. Provider transactions never consult a host-local
// ownership cache. Cold promotions have no dispatch capability.
internal sealed class GovernanceFence(string partition, IEnumerable<InstanceId> candidates,
    InstanceId? confirmation = null)
{
    internal static AsyncLocal<ExecutionGrant?> Owner { get; } = new();
    internal static AsyncLocal<Guid?> Withdrawal { get; } = new();
    private readonly ExecutionGrant? grant = Owner.Value;
    private readonly Guid? withdrawal = Withdrawal.Value;
    private readonly HashSet<Guid> reservations = candidates.Select(id => id.Value).ToHashSet();
    private readonly List<InstanceAuthority> locked = [];

    internal IEnumerable<Guid> Keys => reservations
        .Concat(confirmation is null ? [] : new[] { confirmation.Value })
        .Concat(grant is null ? [] : new[] { grant.Instance }).Distinct().Order();

    internal bool Allows(InstanceAuthority row, DateTimeOffset now)
    {
        if (row.Partition is not null && row.Partition != partition) return false;
        if (grant?.Instance == row.Instance && !row.Owns(grant, now)) return false;
        if (confirmation?.Value == row.Instance && row.Epoch != 0 &&
            (grant?.Instance != row.Instance || !row.CanReserve(partition, now))) return false;
        if (!reservations.Contains(row.Instance)) return true;
        if (withdrawal == row.Instance) return row.Epoch == 0 || grant?.Instance == row.Instance;
        return row.CanReserve(partition, now);
    }

    internal void Signal(InstanceAuthority row)
    {
        if (reservations.Contains(row.Instance) && row.Instance != withdrawal)
            row.SignalReservation();
    }

    internal async Task LockAsync(RelationalInstanceAuthority store, DbConnection connection,
        DbTransaction transaction, CancellationToken token)
    {
        foreach (var key in Keys)
        {
            var (row, _) = await store.LockAsync(connection, transaction, key, token).ConfigureAwait(false);
            locked.Add(row);
        }
    }

    // Sample after waiting for workflow and partition locks. Save observed expiry
    // on rejection, including when the caller later rolls its local decision back.
    internal async Task<bool> ValidateAsync(RelationalInstanceAuthority store, DbConnection connection,
        DbTransaction transaction, CancellationToken token)
    {
        if (locked.Count == 0) return true;
        var now = await store.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        var admitted = true;
        foreach (var row in locked) admitted &= Allows(row, now);
        foreach (var row in locked)
        {
            if (admitted) Signal(row);
            await store.SaveAsync(connection, transaction, row, token).ConfigureAwait(false);
        }
        return admitted;
    }
}
