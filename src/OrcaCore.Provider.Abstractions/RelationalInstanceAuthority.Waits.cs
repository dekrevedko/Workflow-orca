using System.Data.Common;

namespace OrcaCore.Abstractions.Providers;

internal sealed partial class RelationalInstanceAuthority
{
    private readonly string waits = prefix + "orcacore_ordinary_waits";

    // Only the first occurrence in each class competes for a lane. A saturated
    // class can have an arbitrarily long tail without consuming the claim page.
    private string Heads => postgres ? $"""
        select head.wait_id from unnest(string_to_array(@classes,',')) as k(hex)
        cross join lateral (
            select wait_id from {waits} where resource_key=@key and class_key=decode(k.hex,'hex')
            order by queue_seq limit 1
        ) head
        """ : $"""
        select head.wait_id from string_split(@classes,',') k
        cross apply (
            select top (1) wait_id from {waits} with (forceseek)
            where resource_key=@key and class_key=convert(binary(32),k.value,2)
            order by queue_seq
        ) head
        """;

    private async Task<List<OrdinaryHead>> ReadHeadsAsync(DbConnection connection, DbTransaction transaction,
        OrdinaryAdmission request, CancellationToken token)
    {
        if (request.Policy.QueueClasses is not { } classes) return [];
        await using var query = Command(connection, transaction, $"""
            select wait_id,queue_seq,class_key,class_limit from {waits}
            where wait_id in ({Heads})
            """, ("key", request.Key), ("classes", classes));
        await using var reader = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        List<OrdinaryHead> heads = [];
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            heads.Add(new(reader.GetGuid(0), reader.GetInt64(1), (byte[])reader[2],
                reader.IsDBNull(3) ? null : reader.GetInt32(3)));
        return heads;
    }

    // Inspect a bounded page of index hints, never the business checkpoint.
    // A committed wait ID is unique. A removed ID cannot become current again.
    // Use a separate read before the conditional delete so no queue update lock
    // is held while reading an authority being cancelled by a concurrent writer.
    internal async Task ReconcileDueAsync(DbConnection connection, DbTransaction transaction,
        DateTimeOffset now, Guid? after, int limit, CancellationToken token)
    {
        var query = postgres ? $"""
            with page as (
                select instance_id,wait_id,queue_seq from {waits}
                where due_at<=@now and instance_id>@after order by instance_id limit @limit
            )
            select w.instance_id,w.wait_id,w.queue_seq from page w
            left join {table} a on a.instance_id=w.instance_id
            where (a.payload::jsonb -> 'OrdinaryWaits' -> (w.wait_id::text)) is null
            """ : $"""
            with page as (
                select top (@limit) instance_id,wait_id,queue_seq from {waits} with (readpast,readcommittedlock)
                where due_at<=@now and instance_id>@after order by instance_id
            )
            select w.instance_id,w.wait_id,w.queue_seq from page w
            left join {table} a on a.instance_id=w.instance_id
            where not exists (select 1 from openjson(a.payload,'$.OrdinaryWaits') j
                where j.[key]=lower(convert(varchar(36),w.wait_id)))
            """;
        await using var read = Command(connection, transaction, query,
            ("now", now), ("after", after ?? Guid.Empty), ("limit", limit));
        List<(Guid Instance, Guid Wait, long Sequence)> stale = [];
        await using (var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                stale.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2)));
        foreach (var row in stale)
        {
            await using var clear = Command(connection, transaction, $"""
                delete from {waits} where instance_id=@instance and wait_id=@id and queue_seq=@seq and due_at<=@now
                """, ("instance", row.Instance), ("id", row.Wait), ("seq", row.Sequence), ("now", now));
            await clear.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private async Task SaveWaitAsync(DbConnection connection, DbTransaction transaction,
        Guid instance, OrdinaryWait wait, CancellationToken token)
    {
        // Preserve priority on recheck. A missing derived row is recreated with
        // its original sequence from the locked authority, never a fresh ticket.
        await using var update = Command(connection, transaction, $"""
            update {waits} set due_at=@due,resource_key=@key,class_key=@classKey,
                class_limit=nullif(@cap,0),queue_seq=@seq where wait_id=@id and instance_id=@instance
            """, ("due", wait.Due.ToUniversalTime()), ("id", wait.Id), ("instance", instance), ("seq", wait.Sequence),
            ("key", wait.Request.Key), ("classKey", wait.Head.ClassKey), ("cap", wait.Head.Limit ?? 0));
        if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1) return;
        await using var insert = Command(connection, transaction, $"""
            insert into {waits}(wait_id,instance_id,resource_key,class_key,class_limit,queue_seq,due_at)
            values (@id,@instance,@key,@classKey,nullif(@cap,0),@seq,@due)
            """, ("id", wait.Id), ("instance", instance), ("key", wait.Request.Key),
            ("classKey", wait.Head.ClassKey), ("cap", wait.Head.Limit ?? 0),
            ("seq", wait.Sequence), ("due", wait.Due.ToUniversalTime()));
        await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private async Task WakeHeadsAsync(DbConnection connection, DbTransaction transaction, InstanceAuthority row,
        CancellationToken token)
    {
        if (row.RemovedWaits is not null)
            foreach (var id in row.RemovedWaits)
            {
                await using var remove = Command(connection, transaction,
                    $"delete from {waits} where instance_id=@instance and wait_id=@id",
                    ("instance", row.Instance), ("id", id));
                await remove.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        foreach (var request in row.ReleasedResources!.DistinctBy(x => x.Policy.Name).OrderBy(x => x.Policy.Name, StringComparer.Ordinal))
        {
            if (request.Policy.QueueClasses is not { } classes) continue;
            await using var wake = Command(connection, transaction, $"""
                update {waits} set due_at=@now where due_at>@now and wait_id in ({Heads})
                """, ("now", row.Floor.ToUniversalTime()), ("key", request.Key), ("classes", classes));
            await wake.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }
}
