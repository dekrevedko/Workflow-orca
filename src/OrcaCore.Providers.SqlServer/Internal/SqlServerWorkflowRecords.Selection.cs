using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowRecords
{
    internal async Task LoadWorkAsync(OutboxClaimRequest? request, Guid? work, Guid? timer, int timerLimit,
        Func<DateTimeOffset>? clock, CancellationToken token)
    {
        if (work is { } id)
        {
            await SqlServerTransactionLocks.ReserveAsync(connection, transaction, prefix + "orcacore_execution_store",
                "outbox", WorkflowRecord.Digest(id.ToString("D")), token).ConfigureAwait(false);
            await KeysAsync([("outbox", id.ToString("D"))], token, forUpdate: true).ConfigureAwait(false);
            return;
        }
        if (timer is { } timerId)
        {
            await SqlServerTransactionLocks.ReserveAsync(connection, transaction, prefix + "orcacore_execution_store",
                "timer", WorkflowRecord.Digest(timerId.ToString("D")), token).ConfigureAwait(false);
            await KeysAsync([("timer", timerId.ToString("D"))], token, forUpdate: true).ConfigureAwait(false);
            return;
        }
        var utc = clock?.Invoke();
        SqlParameter Now() => new("@utc", System.Data.SqlDbType.DateTimeOffset) { Value = (object?)utc ?? DBNull.Value };
        if (request is null)
        {
            if (timerLimit <= 0) return;
            await QueryAsync($"""
                declare @now datetimeoffset(7)=coalesce(@utc,todatetimeoffset(sysutcdatetime(),'+00:00'));
                select top (@limit) {Columns} from {prefix}orcacore_workflow_records r with (updlock,readpast,readcommittedlock)
                where r.family='timer' and due_at<=@now and (claimed_until is null or claimed_until<=@now)
                order by due_at,convert(char(36),record_id)
                """, token, Now(), new SqlParameter("@limit", timerLimit)).ConfigureAwait(false);
            return;
        }
        if (request.MaxCount <= 0) return;
        if (request.KindSelector?.Matches(OutboxKinds.Continue) != false)
        {
            try
            {
                await SqlServerTransactionLocks.ReserveAsync(connection, transaction, prefix + "orcacore_execution_store",
                    "selection", "continuation", token).ConfigureAwait(false);
            }
            catch (SqlException error) when (error.Number == 51000)
            {
                throw new InvalidOperationException("Continuation selection lock could not be acquired.", error);
            }
        }

        var selector = request.KindSelector;
        var filter = selector is null ? "" : selector.Include is not null
            ? "and lane_digest in (select hashbytes('SHA2_256',value) from openjson(@lanes))"
            : "and lane_digest not in (select hashbytes('SHA2_256',value) from openjson(@lanes))";
        var worker = request.Capabilities;
        var checkAuthority = worker is not null && selector?.Matches(OutboxKinds.Continue) != false;
        var activation = !checkAuthority ? "" : $"""
            insert @eligible
            select distinct a.instance_id, case when s.activation is null then 1 else 0 end
            from (select distinct owner from @ids where continuation=1) p
            join {prefix}orcacore_instance_authority a with (readpast,readcommittedlock) on a.instance_id=p.owner
            {SqlServerWorkflowStore.Coordinates}
            where s.store_id=@store and s.instance_id=a.instance_id
              and (s.activation is null or ({SqlServerWorkflowStore.SamePartition} and {SqlServerWorkflowStore.CanExecute}));
            """;
        // Discovery alone cannot keep a writer from taking a selected authority
        // before the final capability read. Pin only this page, before its work
        // rows, and let the normal refill loop replace any skipped owners.
        var pin = !checkAuthority ? "" : $"""
            delete from @pinned;
            insert @pinned
            select a.instance_id,a.payload from @heads h
            inner loop join {prefix}orcacore_instance_authority a with (updlock,readpast,readcommittedlock,forceseek)
                on a.instance_id=h.owner
            where h.continuation=1 option (force order);
            insert @blocked select h.owner from @heads h where h.continuation=1 and not exists (
                select 1 from @pinned a
                {SqlServerWorkflowStore.Coordinates}
                where a.instance_id=h.owner and s.store_id=@store and s.instance_id=a.instance_id
                  and s.definition_key is not null and {SqlServerWorkflowStore.SamePartition} and {SqlServerWorkflowStore.CanExecute});
            """;
        // The covering index sees the live set and complete stream membership before any
        // READPAST probe. Missing members suppress the stream. Limits apply after eligibility.
        await using var command = Command($"""
            declare @now datetimeoffset(7)=coalesce(@utc,todatetimeoffset(sysutcdatetime(),'+00:00'));
            declare @witness table(id bigint primary key,owner uniqueidentifier);
            declare @ids table(id bigint primary key,digest binary(32),owner uniqueidentifier,continuation bit,
                live bit,turn bigint,record_id uniqueidentifier,tagged bit,active bit,index ix_owner(owner,live));
            insert @ids
            select ordinal,key_digest,instance_id,case when lane_digest=hashbytes('SHA2_256',@continue) then 1 else 0 end,
                case when state=2 and claimed_until>@now then 1 else 0 end,
                case when @hosted=1 then worker_turn else ordinal end,record_id,
                case when worker_instance is null then 0 else 1 end,case when state in (0,2,3) then 1 else 0 end
            from {prefix}orcacore_workflow_records with(index(ix_orcacore_records_lane),readpast,readcommittedlock)
            where family='outbox' {filter};
            -- The first scan is discovery only. Reconstruct full membership for every
            -- potentially runnable stream before ranking. Seek each owner explicitly so
            -- a new, uncommitted stream cannot block an unrelated committed one.
            declare @blocked table(owner uniqueidentifier primary key);
            if @includesContinue=1
            begin
                begin try
                    insert @witness
                    select m.ordinal,m.instance_id
                    from (select distinct owner from @ids where continuation=1 and active=1) o
                    inner loop join {prefix}orcacore_workflow_records m
                        with(index(ix_orcacore_records_membership),forceseek,readcommittedlock,nowait)
                        on m.family='outbox' and m.instance_id=o.owner and m.lane_digest=hashbytes('SHA2_256',@continue)
                    option (force order);
                end try
                begin catch
                    if error_number()<>1222 or xact_state()<>1 throw;
                    -- A concurrent insert may hold a membership key. Never skip a
                    -- single member. Discard partial results and isolate the owner.
                    delete from @witness;
                    declare @owner uniqueidentifier;
                    declare owners cursor local fast_forward for
                        select distinct owner from @ids where continuation=1 and active=1 order by owner;
                    open owners;
                    fetch next from owners into @owner;
                    while @@fetch_status=0
                    begin
                        begin try
                            insert @witness
                            select m.ordinal,m.instance_id from {prefix}orcacore_workflow_records m
                                with(index(ix_orcacore_records_membership),forceseek,readcommittedlock,nowait)
                            where m.family='outbox' and m.instance_id=@owner and m.lane_digest=hashbytes('SHA2_256',@continue);
                        end try
                        begin catch
                            if error_number()<>1222 or xact_state()<>1 throw;
                            delete from @witness where owner=@owner;
                            insert @blocked values(@owner);
                        end catch;
                        fetch next from owners into @owner;
                    end;
                    close owners;
                    deallocate owners;
                end catch;
            end;
            insert @blocked select distinct m.owner from @witness m
                where not exists(select 1 from @ids i where i.id=m.id and i.owner=m.owner and i.continuation=1);
            delete from @ids where active=0;
            declare @eligible table(owner uniqueidentifier primary key,missing bit);
            {activation}
            declare @writerKeys table(digest binary(32) primary key, original nvarchar(max) collate Latin1_General_100_BIN2);
            insert @writerKeys select hashbytes('SHA2_256',value),value from openjson(@writers);
            declare @seen table(id bigint primary key,owner uniqueidentifier,compatible bit);
            insert @seen
            select i.id,i.owner,case when
                (w.writer_key is null or exists(select 1 from @writerKeys v
                   where v.digest=hashbytes('SHA2_256',w.writer_key) and w.writer_key=v.original
                     and datalength(w.writer_key)=datalength(v.original)))
                and (i.continuation=1 and @hosted=1 and (w.worker_instance is null or w.worker_instance=i.owner)
                    or (i.continuation=0 or @hosted=0) and w.worker_instance is null)
                and (w.lane<>@external and (i.continuation=0 or @hosted=0) or
                    ((w.due_at is null or w.due_at<=@now) and
                    (w.destination is null or (w.destination=@destination and datalength(w.destination)=datalength(@destination)))))
                and (w.lane<>N'dag-run-ready-v1' or w.recipient_id is null or w.recipient_id=@recipient)
                then 1 else 0 end
            from @ids i inner loop join {prefix}orcacore_workflow_records w with(readpast,readcommittedlock,forceseek)
                on w.family='outbox' and w.key_digest=i.digest
            where i.live=0;
            insert @blocked select distinct i.owner from @ids i left join @seen v on v.id=i.id
               where i.continuation=1 and (v.id is null or i.live=1)
               and not exists(select 1 from @blocked b where b.owner=i.owner);
            declare @candidates table(id bigint primary key,owner uniqueidentifier,digest binary(32),turn bigint,
                continuation bit,missing bit,tagged bit,sort_id char(36));
            insert @candidates
            select i.id,i.owner,i.digest,i.turn,i.continuation,isnull(e.missing,0),i.tagged,convert(char(36),i.record_id)
            from @ids i join @seen v on v.id=i.id and v.compatible=1
            left join @eligible e on e.owner=i.owner and i.continuation=1
            left join @blocked b on b.owner=i.owner
            where i.continuation=0 or b.owner is null and (@hosted=0 or e.owner is not null);

            declare @pinned table(instance_id uniqueidentifier primary key,payload nvarchar(max));
            declare @page table(id bigint primary key,owner uniqueidentifier,digest binary(32),continuation bit);
            declare @heads table(id bigint primary key,owner uniqueidentifier,continuation bit,index ix_heads(owner));
            declare @ready table(id bigint primary key,owner uniqueidentifier,continuation bit);
            declare @probe table(id bigint primary key,owner uniqueidentifier,digest binary(32),continuation bit);
            declare @locked table(id bigint primary key,owner uniqueidentifier,until_time datetimeoffset(7));
            declare @more int=1,@remaining int=@limit;
            while @more>0 and @remaining>0
            begin
                delete from @page;
                delete from @heads;
                ;with ranked as (
                    select *,row_number() over(partition by owner,continuation order by turn,sort_id) as slot
                    from @candidates where missing=0
                )
                insert @heads
                select top (@remaining) id,owner,continuation from ranked
                where slot=1 or continuation=0 or @hosted=0 order by turn,sort_id;
                {pin}
                insert @page
                select r.id,r.owner,r.digest,r.continuation
                from @heads h join @candidates r on h.id=r.id;
                if @per>1
                begin
                    ;with ranked as (
                        select c.*,row_number() over(partition by c.owner order by c.turn,c.sort_id) as slot
                        from @candidates c join @heads h on c.owner=h.owner and h.continuation=1
                        join @ids firstMember on firstMember.id=h.id
                        where c.continuation=1 and c.id<>h.id and firstMember.tagged=1 and c.tagged=1
                    )
                    insert @page select id,owner,digest,continuation from ranked where slot<@per;
                end;
                select @more=count(*) from @page;
                delete from @probe;
                delete from @locked;
                insert @probe select id,owner,digest,continuation from @page where continuation=0;
                insert @probe select i.id,i.owner,i.digest,i.continuation from @ids i
                    where i.continuation=1 and exists(select 1 from @heads h where h.continuation=1 and h.owner=i.owner)
                        and not exists(select 1 from @blocked b where b.owner=i.owner);
                insert @locked
                select p.id,p.owner,w.claimed_until from @probe p
                inner loop join {prefix}orcacore_workflow_records w with(updlock,readpast,readcommittedlock,forceseek)
                    on w.family='outbox' and w.key_digest=p.digest and w.ordinal=p.id
                where w.state in (0,3) or (w.state=2 and (w.claimed_until is null or w.claimed_until<=@now));
                insert @blocked select distinct p.owner from @probe p
                    where p.continuation=1 and not exists(select 1 from @locked q where q.id=p.id)
                      and not exists(select 1 from @blocked b where b.owner=p.owner);
                insert @ready select p.id,p.owner,p.continuation from @page p join @locked l on l.id=p.id
                    where p.continuation=0 or not exists(select 1 from @blocked b where b.owner=p.owner);
                -- The final time sample may move backwards. Remember any sibling lease
                -- which would then be live, without fetching that sibling's payload.
                select @latestExpiry=max(until_time) from (
                    select @latestExpiry as until_time union all
                    select l.until_time from @locked l join @probe p on p.id=l.id where p.continuation=1
                ) expiries;
                delete c from @candidates c inner join @page p on c.id=p.id;
                delete c from @candidates c where c.continuation=1 and
                    (c.owner in(select owner from @blocked) or
                    (@hosted=1 and c.owner in (select owner from @heads where continuation=1)));
                set @remaining=@limit-(select count(*) from @ready where continuation=0 or @hosted=0)
                     -(select count(distinct owner) from @ready where continuation=1 and @hosted=1);
            end;
            select {Columns} from @ready q inner loop join {prefix}orcacore_workflow_records r on r.ordinal=q.id
              order by r.ordinal;
            select distinct owner from @candidates where missing=1;
            """);
        command.Parameters.Add(Now());
        var expiry = command.Parameters.Add("@latestExpiry", System.Data.SqlDbType.DateTimeOffset);
        expiry.Direction = System.Data.ParameterDirection.InputOutput;
        expiry.Value = DBNull.Value;
        command.Parameters.AddWithValue("@includesContinue", selector?.Matches(OutboxKinds.Continue) != false);
        command.Parameters.AddWithValue("@hosted", worker is not null);
        command.Parameters.AddWithValue("@continue", OutboxKinds.Continue);
        command.Parameters.AddWithValue("@external", OutboxKinds.WorkflowEvent);
        command.Parameters.AddWithValue("@limit", request.Grouping?.Workers ?? request.MaxCount);
        command.Parameters.AddWithValue("@per", request.Grouping?.PerInstance ?? 1);
        command.Parameters.Add(TextParameter("@lanes", WorkflowRecord.Json(selector?.Include ?? selector?.Exclude)));
        command.Parameters.Add(TextParameter("@writers", WorkflowRecord.Json(worker?.Writers ?? new HashSet<string>())));
        command.Parameters.Add(new SqlParameter("@destination", System.Data.SqlDbType.NVarChar, -1)
            { Value = (object?)worker?.Destination ?? DBNull.Value });
        command.Parameters.Add(new SqlParameter("@recipient", System.Data.SqlDbType.UniqueIdentifier)
            { Value = (object?)request.RecipientHostId ?? DBNull.Value });
        if (worker is not null) SqlServerWorkflowStore.AddParameters(command, worker);
        await ReadRowsAsync(command, token, includeRepair: true).ConfigureAwait(false);
        latestExpiry = expiry.Value as DateTimeOffset?;
    }
}
