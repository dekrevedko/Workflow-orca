using System.Data.Common;

namespace OrcaCore.Abstractions.Providers;

// Capture the command scope once. Provider transactions never consult a host-local
// ownership cache. Cold promotions have no dispatch capability.
internal sealed class GovernanceFence(string partition, IEnumerable<InstanceId> candidates,
    InstanceId? confirmation = null)
{
    internal static AsyncLocal<ExecutionGrant?> Owner { get; } = new();
    internal sealed record Close(Guid Instance, Guid? Intent, Guid? IntentStore, string? ConfirmationToken,
        long HeadVersion, ProtectedPosition Position, string Token, string Receipt);
    internal static AsyncLocal<Close?> Disposition { get; } = new();
    private readonly Close? close = Disposition.Value;
    internal static AsyncLocal<Guid?> Withdrawal { get; } = new();
    // A long-running turn can span grant renewal. Snapshot the owning turn's
    // latest revision for each new operation, then freeze it for that transaction.
    internal static AsyncLocal<Func<ExecutionGrant>?> CurrentRevision { get; } = new();
    private readonly ExecutionGrant? grant = Disposition.Value is null && CurrentRevision.Value is { } current
        ? current() : Owner.Value;
    private readonly Guid? withdrawal = Withdrawal.Value;
    private readonly HashSet<Guid> reservations = candidates.Select(id => id.Value).ToHashSet();
    private readonly List<InstanceAuthority> locked = [];

    internal (InstanceId Instance, long Version)? ExpectedHead =>
        close is null ? null : (InstanceId.Parse(close.Instance.ToString()), close.HeadVersion);

    internal IEnumerable<Guid> Keys => reservations
        .Concat(confirmation is null ? [] : new[] { confirmation.Value })
        .Concat(grant is null ? [] : new[] { grant.Instance }).Distinct().Order();

    internal bool Allows(InstanceAuthority row, DateTimeOffset now)
    {
        if (row.Partition is not null && row.Partition != partition) return false;
        if (grant?.Instance == row.Instance && (!row.Owns(grant, now) || grant != row.Current)) return false;
        if (close?.Instance == row.Instance)
        {
            if (row.Purged || row.Partition != partition || !reservations.Contains(row.Instance) ||
                row.EvidenceCheckAt is not null || row.ProtectedHead != close.Position ||
                row.DispositionReceipts.ContainsKey(close.Token)) return false;
            if (close.Intent is { } intent)
                return grant?.Instance == row.Instance && row.Settlements.TryGetValue(intent, out var duty) &&
                    duty.Store != Guid.Empty && duty.Store == close.IntentStore;
            // A trusted confirmation is authorized by the detached checkpoint. No
            // workflow execution grant is borrowed from its previous terminal owner.
            return close.ConfirmationToken is not null;
        }
        if (confirmation?.Value == row.Instance && row.Epoch != 0 &&
            (grant?.Instance != row.Instance || !row.CanReserve(partition, now))) return false;
        if (!reservations.Contains(row.Instance)) return true;
        if (withdrawal == row.Instance) return row.Epoch == 0 || grant?.Instance == row.Instance;
        return row.CanReserve(partition, now);
    }

    internal void Signal(InstanceAuthority row)
    {
        if (close?.Instance == row.Instance)
        {
            row.DispositionReceipts.Add(close.Token, close.Receipt);
            if (close.ConfirmationToken is { } token)
            {
                row.PendingConfirmations.Add(token);
                if (row.Current is null) row.RecoverAt = row.Floor;
            }
            return;
        }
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
        DbTransaction transaction, CancellationToken token, bool deferSignals = false)
    {
        if (locked.Count == 0) return true;
        var now = await store.TimeAsync(connection, transaction, token).ConfigureAwait(false);
        var admitted = true;
        foreach (var row in locked) admitted &= Allows(row, now);
        foreach (var row in locked)
        {
            if (admitted && !deferSignals) Signal(row);
            await store.SaveAsync(connection, transaction, row, token).ConfigureAwait(false);
        }
        return admitted;
    }

    internal async Task SignalCommittedAsync(RelationalInstanceAuthority store, DbConnection connection,
        DbTransaction transaction, CancellationToken token)
    {
        foreach (var row in locked)
        {
            Signal(row);
            await store.SaveAsync(connection, transaction, row, token).ConfigureAwait(false);
        }
    }
}
