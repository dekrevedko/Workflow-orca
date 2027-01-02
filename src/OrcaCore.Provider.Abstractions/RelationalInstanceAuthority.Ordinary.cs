using System.Data.Common;
using System.Text.Json;

namespace OrcaCore.Abstractions.Providers;

internal sealed partial class RelationalInstanceAuthority
{
    private readonly string budgets = prefix + "orcacore_ordinary_budgets";

    // Discovery holds no application locks. SQL Server repeats this read after its
    // exact-key reservations and retries routing if the witness set changed.
    internal static async Task<Guid[]> DiscoverOrdinaryAsync(DbConnection connection, DbTransaction transaction,
        string prefix, OrdinaryAdmission request, CancellationToken token)
    {
        await using var read = Command(connection, transaction,
            $"select payload from {prefix}orcacore_ordinary_budgets with (readcommittedlock,forceseek) where resource_key=@key",
            ("key", request.Key));
        var budget = await read.ExecuteScalarAsync(token).ConfigureAwait(false) is string payload
            ? DecodeBudget(payload) : OrdinaryBudget.Empty(request);
        return budget.Owners(request.Dispatch.Grant.Instance);
    }

    private static OrdinaryBudget DecodeBudget(string payload) =>
        JsonSerializer.Deserialize(payload, OrdinaryJson.Default.OrdinaryBudget)
        ?? throw new InvalidDataException("Missing ordinary budget payload.");

    internal sealed record OrdinaryLocks(OrdinaryBudget Before, Dictionary<Guid, InstanceAuthority> Owners,
        bool Insert, byte[] Key, List<OrdinaryHead> Heads)
    {
        internal OrdinaryBudget? After { get; private set; }
        internal DateTimeOffset? PostgreSqlElectionTime { get; init; }

        internal bool Prepare(ref ProviderCommitBatch batch, DateTimeOffset now)
        {
            After = Before.Prepare(batch, Owners, now, Heads, out var wait);
            if (wait is not null) batch = wait.Apply(batch);
            return After is not null;
        }
    }

    internal async Task<OrdinaryLocks?> LockOrdinaryAsync(DbConnection connection, DbTransaction transaction,
        OrdinaryAdmission request, Guid[]? reservedOwners, CancellationToken token)
    {
        var key = request.Key;
        var empty = OrdinaryBudget.Empty(request);
        if (!postgres) ArgumentNullException.ThrowIfNull(reservedOwners);
        // Separate statements preserve READ COMMITTED visibility after a
        // concurrent cold insert. Send both in one PostgreSQL request.
        await using var read = postgres
            ? Command(connection, transaction, $"""
                insert into {budgets}(resource_key,payload) values (@key,@payload) on conflict do nothing;
                select payload from {budgets} where resource_key=@key for update
                """, ("key", key), ("payload", JsonSerializer.Serialize(empty, OrdinaryJson.Default.OrdinaryBudget)))
            : Command(connection, transaction,
                $"select payload from {budgets} with (updlock,readcommittedlock,forceseek) where resource_key=@key",
                ("key", key));
        var raw = await read.ExecuteScalarAsync(token).ConfigureAwait(false);
        if (postgres && raw is null) throw new InvalidDataException("Ordinary budget disappeared.");
        var budget = raw is null ? empty : DecodeBudget((string)raw);
        var ids = budget.Owners(request.Dispatch.Grant.Instance);
        if (reservedOwners is not null && !ids.SequenceEqual(reservedOwners)) return null;
        Dictionary<Guid, InstanceAuthority> owners = [];
        if (postgres)
        {
            var (heads, time) = await ReadPostgreSqlOwnersAsync(connection, transaction, ids, owners, request, token)
                .ConfigureAwait(false);
            return new(budget, owners, false, key, heads) { PostgreSqlElectionTime = time };
        }
        await ReadReservedOwnersAsync(connection, transaction, ids, owners, token).ConfigureAwait(false);
        return new(budget, owners, raw is null, key,
            await ReadSqlServerHeadsAsync(connection, transaction, request, token).ConfigureAwait(false));
    }

    // Lock in the same sorted GUID order as the existing one-row path.
    // No witness is initialized on this path. Take the election time only
    // once, after the last owner and the separate queue-head statement.
    private async Task<(List<OrdinaryHead> Heads, DateTimeOffset Time)> ReadPostgreSqlOwnersAsync(
        DbConnection connection, DbTransaction transaction, Guid[] ids, Dictionary<Guid, InstanceAuthority> owners,
        OrdinaryAdmission request, CancellationToken token)
    {
        var classes = request.Policy.QueueClasses;
        var sql = $"""
            select a.payload,(select incarnation from {store} where protocol=2),a.instance_id
            from unnest(@ids) with ordinality as i(id,position)
            join {table} a on a.instance_id=i.id
            order by i.position for update of a
            """;
        const string election = "; select clock_timestamp()";
        await using var command = classes is null
            ? Command(connection, transaction, sql + election, ("ids", ids))
            : Command(connection, transaction, sql + "; " + Heads + election,
                ("ids", ids), ("key", request.Key), ("classes", classes));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        foreach (var id in ids)
        {
            if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetGuid(2) != id)
                throw new InvalidOperationException("Missing instance authority.");
            owners.Add(id, ReadAuthority(reader, id, created: false).Row);
        }
        List<OrdinaryHead> heads = [];
        if (classes is not null)
        {
            if (!await reader.NextResultAsync(token).ConfigureAwait(false))
                throw new InvalidDataException("Missing ordinary queue heads.");
            heads = await ReadHeadsAsync(reader, token).ConfigureAwait(false);
        }
        if (!await reader.NextResultAsync(token).ConfigureAwait(false) ||
            !await reader.ReadAsync(token).ConfigureAwait(false))
            throw new InvalidDataException("Missing election time after ordinary queue heads.");
        return (heads, clock.TestUtcNow?.Invoke() ?? ToUtc(reader.GetValue(0)));
    }

    // SQL Server's append transaction already pinned the store and reserved
    // every aggregate in canonical order. Keep that order for the row locks,
    // without another pin, reservation and clock round trip per witness.
    private async Task ReadReservedOwnersAsync(DbConnection connection, DbTransaction transaction, Guid[] ids,
        Dictionary<Guid, InstanceAuthority> owners, CancellationToken token)
    {
        var keys = JsonSerializer.Serialize(ids.Select(id => id.ToString("D")).ToArray(), OrdinaryJson.Default.StringArray);
        await using var command = Command(connection, transaction, $"""
            declare @incarnation uniqueidentifier = (select incarnation from {store} where protocol=2);
            declare @id uniqueidentifier;
            declare witnesses cursor local fast_forward for
                select convert(uniqueidentifier,[value]) from openjson(@ids) order by convert(int,[key]);
            open witnesses;
            fetch next from witnesses into @id;
            while @@fetch_status=0
            begin
                select payload,@incarnation from {table} with (updlock,holdlock,forceseek) where instance_id=@id;
                fetch next from witnesses into @id;
            end
            close witnesses;
            deallocate witnesses;
            """, ("ids", keys));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        foreach (var id in ids)
        {
            if (owners.Count != 0 && !await reader.NextResultAsync(token).ConfigureAwait(false) ||
                !await reader.ReadAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("Missing instance authority.");
            owners.Add(id, ReadAuthority(reader, id, created: false).Row);
        }
    }

    internal async Task DiscardColdBudgetAsync(DbConnection connection, DbTransaction transaction,
        OrdinaryLocks locked, CancellationToken token)
    {
        // PostgreSQL claims absence with a unique insert. An invalid or stale first
        // writer cannot install its policy merely by losing the ownership election.
        if (!postgres || locked.Before.Revision != 0) return;
        await using var remove = Command(connection, transaction,
            $"delete from {budgets} where resource_key=@key", ("key", locked.Key));
        await remove.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    internal async Task SaveOrdinaryAndOwnerAsync(DbConnection connection, DbTransaction transaction,
        OrdinaryLocks locked, ProviderCommitBatch batch, CancellationToken token)
    {
        var next = locked.After ?? throw new InvalidOperationException("No confirmed ordinary admission.");
        next.Commit(batch, locked.Before, locked.Owners);
        if (batch.Parked is { } wait)
        {
            // The owner can also release other resources when it is saved below.
            var owner = locked.Owners[batch.StreamId.InstanceId.Value];
            await LockQueuesAsync(connection, transaction,
                (owner.ReleasedResources ?? []).Append(wait.Request), token).ConfigureAwait(false);
            await SaveWaitAsync(connection, transaction, batch.StreamId.InstanceId.Value, wait, token).ConfigureAwait(false);
        }
        foreach (var (id, witness) in locked.Owners)
        {
            if (id == batch.StreamId.InstanceId.Value) continue;
            if (locked.Before.Active.Any(x => x.Dispatch.Grant.Instance == id &&
                witness.Activity[x.Dispatch.Id].OrdinaryExpired))
                await SaveAsync(connection, transaction, witness, token).ConfigureAwait(false);
        }

        var current = locked.Owners[batch.StreamId.InstanceId.Value];
        var payload = JsonSerializer.Serialize(next, OrdinaryJson.Default.OrdinaryBudget);
        if (postgres)
        {
            // The cold insert already ran. These two keyed updates must
            // each affect exactly one row, in the existing write order.
            await SaveAsync(connection, transaction, current, token, (locked.Key, payload)).ConfigureAwait(false);
            return;
        }
        var sql = locked.Insert
            ? $"insert into {budgets}(resource_key,payload) values (@key,@payload)"
            : $"update {budgets} set payload=@payload where resource_key=@key";
        await using var save = Command(connection, transaction, sql, ("key", locked.Key),
            ("payload", payload));
        if (await save.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Ordinary budget changed during admission.");
        await SaveAsync(connection, transaction, current, token).ConfigureAwait(false);
    }
}
