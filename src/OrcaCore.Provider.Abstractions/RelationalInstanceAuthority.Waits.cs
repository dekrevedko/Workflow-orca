using System.Buffers.Binary;
using System.Data.Common;

namespace OrcaCore.Abstractions.Providers;

internal sealed partial class RelationalInstanceAuthority
{
    private readonly string waits = prefix + "orcacore_ordinary_waits";

    // Only the first occurrence in each class competes for a lane. A saturated
    // class can have an arbitrarily long tail without consuming the claim page.
    // SQL Server finishes the index read before touching the rows. A lookup that
    // still holds the index key can deadlock with a writer removing that wait.
    private string Heads => postgres ? $"""
        select head.* from unnest(string_to_array(@classes,',')) as k(hex)
        cross join lateral (
            select wait_id,queue_seq,class_key,class_limit from {waits}
            where resource_key=@key and class_key=decode(k.hex,'hex')
            order by queue_seq limit 1
        ) head
        """ : $"""
        declare @heads table (wait_id uniqueidentifier, queue_seq bigint, class_key binary(32));
        insert into @heads
            select head.wait_id,head.queue_seq,head.class_key from string_split(@classes,',') k
            cross apply (
                select top (1) wait_id,queue_seq,class_key from {waits} with (forceseek)
                where resource_key=@key and class_key=convert(binary(32),k.value,2)
                order by queue_seq
            ) head;
        """;

    private async Task<List<OrdinaryHead>> ReadSqlServerHeadsAsync(DbConnection connection, DbTransaction transaction,
        OrdinaryAdmission request, CancellationToken token)
    {
        if (request.Policy.QueueClasses is not { } classes) return [];
        // A head removed between the SQL Server reads still counts as a predecessor.
        // Its class may hold a later wait that this candidate must not overtake.
        await using var query = Command(connection, transaction, $"""
            {Heads}
            select h.wait_id,h.queue_seq,h.class_key,w.class_limit from @heads h
            left join {waits} w on w.wait_id=h.wait_id
            """, ("key", request.Key), ("classes", classes));
        await using var reader = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await ReadHeadsAsync(reader, token).ConfigureAwait(false);
    }

    private static async Task<List<OrdinaryHead>> ReadHeadsAsync(DbDataReader reader, CancellationToken token)
    {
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
    // SQL Server must also finish the page before that read, and must skip a locked
    // authority. It would otherwise keep the wait, or every authority already read,
    // locked while it waits for a writer that needs one of them. A skipped authority
    // says nothing about its wait. Only a confirmed absence makes the wait stale.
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
            declare @page table (instance_id uniqueidentifier, wait_id uniqueidentifier, queue_seq bigint);
            insert into @page
                select top (@limit) instance_id,wait_id,queue_seq from {waits} with (readpast,readcommittedlock)
                where due_at<=@now and instance_id>@after order by instance_id;
            declare @stale table (instance_id uniqueidentifier, wait_id uniqueidentifier, queue_seq bigint);
            insert into @stale
                select w.instance_id,w.wait_id,w.queue_seq from @page w
                inner join {table} a with (readpast,readcommittedlock) on a.instance_id=w.instance_id
                where not exists (select 1 from openjson(a.payload,'$.OrdinaryWaits') j
                    where j.[key]=lower(convert(varchar(36),w.wait_id)));
            declare @absent table (instance_id uniqueidentifier, wait_id uniqueidentifier, queue_seq bigint);
            insert into @absent select * from @page w
                where not exists (select 1 from {table} a with (nolock,forceseek) where a.instance_id=w.instance_id);
            insert into @stale select * from @absent w
                where not exists (select 1 from {table} a with (readcommittedlock,forceseek) where a.instance_id=w.instance_id);
            select instance_id,wait_id,queue_seq from @stale order by instance_id;
            """;
        await using var read = Command(connection, transaction, query,
            ("now", now), ("after", after ?? Guid.Empty), ("limit", limit));
        List<(Guid Instance, Guid Wait, long Sequence)> stale = [];
        await using (var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                stale.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2)));
        // The page can span several resources, so it cannot follow the queue lock
        // order. Never wait for a row while holding another. The next pass retries.
        var remove = postgres ? $"""
            delete from {waits} where wait_id in (select wait_id from {waits}
                where instance_id=@instance and wait_id=@id and queue_seq=@seq and due_at<=@now for update skip locked)
            """ : $"""
            delete from {waits} with (readpast,readcommittedlock)
            where instance_id=@instance and wait_id=@id and queue_seq=@seq and due_at<=@now
            """;
        foreach (var row in stale)
        {
            await using var clear = Command(connection, transaction, remove, ("instance", row.Instance), ("id", row.Wait), ("seq", row.Sequence), ("now", now));
            await clear.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    // Removing waits and waking their successors touches rows of several instances.
    // Two writers can each hold a row the other needs. Reserve the resources first,
    // in one order and after every budget and authority. No other workflow lock is
    // requested while waiting here. PostgreSQL needs a separate statement so the
    // next one sees what the previous holder committed.
    private async Task LockQueuesAsync(DbConnection connection, DbTransaction transaction,
        IEnumerable<OrdinaryAdmission> requests, CancellationToken token)
    {
        var keys = requests.Where(x => x.Policy.QueueClasses is not null).Select(x => x.Key).ToArray();
        if (!postgres)
        {
            await SqlServerTransactionLocks.ReserveManyAsync(connection, transaction, store,
                keys.Select(Convert.ToHexString).Distinct().Order(StringComparer.Ordinal)
                    .Select(key => ("ordinary-queue", key, false)), token).ConfigureAwait(false);
            return;
        }
        // Order by the lock itself. Distinct resources can share a prefix.
        foreach (var key in keys.Select(key => BinaryPrimitives.ReadInt32BigEndian(key)).Distinct().Order())
        {
            await using var reserve = Command(connection, transaction,
                $"select pg_advisory_xact_lock('{waits}'::regclass::oid::integer,@key)", ("key", key));
            await reserve.ExecuteNonQueryAsync(token).ConfigureAwait(false);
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
        await LockQueuesAsync(connection, transaction, row.ReleasedResources!, token).ConfigureAwait(false);
        if (row.RemovedWaits is not null)
            foreach (var id in row.RemovedWaits)
            {
                await using var remove = Command(connection, transaction,
                    $"delete from {waits} where instance_id=@instance and wait_id=@id",
                    ("instance", row.Instance), ("id", id));
                await remove.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
        var found = false;
        foreach (var request in row.ReleasedResources!.DistinctBy(x => x.Policy.Name).OrderBy(x => x.Policy.Name, StringComparer.Ordinal))
        {
            if (request.Policy.QueueClasses is not { } classes)
            {
                found = true;
                continue;
            }
            // The existence check and the update share exactly the same
            // heads. Even a head that was already due needs a fresh hint.
            // Counting changed rows would lose that signal.
            await using var wake = Command(connection, transaction, postgres ? $"""
                with heads as materialized ({Heads}), advanced as (
                    update {waits} set due_at=@now where due_at>@now and wait_id in (select wait_id from heads)
                    returning wait_id
                )
                select exists (select 1 from heads)
                """ : $"""
                {Heads}
                update w set due_at=@now from @heads h
                inner loop join {waits} w with (forceseek) on w.wait_id=h.wait_id where w.due_at>@now;
                select cast(case when exists (select 1 from @heads) then 1 else 0 end as bit);
                """, ("now", row.Floor.ToUniversalTime()), ("key", request.Key), ("classes", classes));
            var exists = await wake.ExecuteScalarAsync(token).ConfigureAwait(false);
            found |= exists is not false;
        }
        row.ReleaseEffect!.NeedsWake = found;
    }
}
