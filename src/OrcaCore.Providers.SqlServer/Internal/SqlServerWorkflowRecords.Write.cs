using System.Data;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;
using static OrcaCore.Providers.SqlServer.Internal.WorkflowRecord;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowRecords
{
    internal async Task ImportAsync(StateSnapshot snapshot, CancellationToken token)
    {
        if (original.Count != 0 || heads.Count != 0)
            throw new InvalidOperationException("Import requires a fresh target transaction.");
        counterLoaded = true;
        await SaveAsync(snapshot, token, import: true).ConfigureAwait(false);
    }

    private sealed record Change(WorkflowRecord Item, long? Prior, bool Delete);

    internal async Task SaveAsync(StateSnapshot snapshot, CancellationToken token, bool import = false)
    {
        if (snapshot.NextInboxAcceptanceSequence != highWater)
        {
            if (!counterLoaded || snapshot.NextInboxAcceptanceSequence < highWater)
                throw new InvalidDataException("Invalid inbox high-water transition.");
            await using var command = Command($"""
                update {prefix}orcacore_acceptance set high_water=@next where singleton=1 and high_water=@prior;
                if @@rowcount<>1 throw 51000,'Inbox acceptance changed before commit.',1;
                """);
            command.Parameters.AddWithValue("@prior", highWater);
            command.Parameters.AddWithValue("@next", snapshot.NextInboxAcceptanceSequence);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        foreach (var stream in snapshot.Streams)
        {
            var id = stream.InstanceId.Value;
            var exists = heads.TryGetValue(id, out var prior);
            if (exists && stream.Events.Count == 0) continue;
            await using var command = Command((exists
                ? $"update {prefix}orcacore_stream_heads set stream_version=@next where instance_id=@id and stream_version=@prior;"
                : $"insert {prefix}orcacore_stream_heads(instance_id,stream_version) values(@id,@next);") + $"""

                if @@rowcount<>1 throw 51000,'Unexpected workflow stream head.',1;
                insert {prefix}orcacore_stream_events(instance_id,stream_version,event_type,payload)
                select @id,@prior+convert(bigint,e.[key])+1,v.event_type,v.payload
                from openjson(@events) e
                cross apply openjson(e.value) with(event_type nvarchar(max) '$.eventType',payload nvarchar(max) '$.payload') v
                option (loop join, force order);
                if @@rowcount<>@next-@prior throw 51000,'Incomplete workflow append.',1;
                """);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@prior", prior);
            command.Parameters.AddWithValue("@next", checked(prior + stream.Events.Count));
            command.Parameters.Add(TextParameter("@events", Json(stream.Events)));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        foreach (var id in heads.Keys.Except(snapshot.Streams.Select(s => s.InstanceId.Value)))
        {
            await using var remove = Command($"""
                delete {prefix}orcacore_stream_events where instance_id=@id;
                delete {prefix}orcacore_stream_heads where instance_id=@id and stream_version=@prior;
                if @@rowcount<>1 throw 51000,'Workflow changed during purge.',1;
                """);
            remove.Parameters.AddWithValue("@id", id);
            remove.Parameters.AddWithValue("@prior", heads[id]);
            await remove.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }

        var changes = new List<Change>();
        var seen = new HashSet<(string, string)>();
        var rotation = new List<int>();
        foreach (var item in Encode(snapshot, ordered))
        {
            var key = (item.Family, item.Key);
            if (!seen.Add(key)) throw new InvalidDataException("Duplicate workflow record.");
            var exists = original.TryGetValue(key, out var old);
            if (exists && old.Record == item) continue;
            if (!import && item.Family == "outbox" && (!exists || item.Turn != old.Record.Turn))
                rotation.Add(changes.Count);
            changes.Add(new(item, exists ? old.Revision : null, false));
        }
        foreach (var (key, previous) in original)
            if (!seen.Contains(key)) changes.Add(new(previous.Record, previous.Revision, true));
        if (changes.Count == 0) return;
        const int rowsPerStatement = 256;
        if (rotation.Count > rowsPerStatement)
        {
            // One contiguous reservation for a multi-page import-sized write.
            // Thousands of uncached NEXT VALUE calls can exceed the command budget.
            await using var sequence = Command("""
                declare @first sql_variant, @last sql_variant;
                exec sys.sp_sequence_get_range @sequence_name=@name, @range_size=@size,
                    @range_first_value=@first output, @range_last_value=@last output;
                select convert(bigint,@first), convert(bigint,@last);
                """);
            sequence.Parameters.AddWithValue("@name", prefix + "orcacore_worker_turn");
            sequence.Parameters.AddWithValue("@size", (long)rotation.Count);
            await using var reader = await sequence.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetInt64(0) <= 0 ||
                reader.GetInt64(1) != checked(reader.GetInt64(0) + (rotation.Count - 1L)))
                throw new InvalidDataException("Unexpected SQL Server worker turn range.");
            var first = reader.GetInt64(0);
            var offset = 0;
            foreach (var i in rotation.OrderBy(i => changes[i].Item.Turn))
                SetTurn(i, checked(first + offset++));
        }
        else if (rotation.Count > 0)
        {
            // Global positions may interleave across independent writers. Read every
            // issued value, never infer a contiguous range from the first one.
            await using var sequence = Command($"""
                select next value for {prefix}orcacore_worker_turn over (order by convert(int, [key]))
                from openjson(@slots)
                order by convert(int, [key]);
                """);
            sequence.Parameters.Add(TextParameter("@slots", Json(rotation)));
            await using var reader = await sequence.ExecuteReaderAsync(token).ConfigureAwait(false);
            long priorTurn = 0;
            foreach (var i in rotation.OrderBy(i => changes[i].Item.Turn))
            {
                if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.GetInt64(0) <= priorTurn)
                    throw new InvalidDataException("Missing or unordered SQL Server worker turn.");
                priorTurn = reader.GetInt64(0);
                SetTurn(i, priorTurn);
            }
            if (await reader.ReadAsync(token).ConfigureAwait(false))
                throw new InvalidDataException("Unexpected extra SQL Server worker turn.");
        }

        void SetTurn(int index, long turn)
        {
            var item = changes[index].Item;
            var row = Parse<StoredOutboxRecord>(item.Payload) with { WorkerTurn = turn };
            changes[index] = changes[index] with { Item = Work(row) };
        }
        // Cap the JSON shredding and index maintenance per statement. Every page runs
        // under the original exclusion, single transaction and shared time budget.
        if (SmallAdmission(changes))
        {
            // Match the set writer's update-before-insert and stable insertion order.
            foreach (var change in changes.OrderBy(change => change.Prior is null))
                await WriteAdmissionRecordAsync(change, token).ConfigureAwait(false);
        }
        else if (changes.Count <= rowsPerStatement) await WriteChangesAsync(changes, token).ConfigureAwait(false);
        else
            foreach (var page in changes.Chunk(rowsPerStatement))
                await WriteChangesAsync([.. page], token).ConfigureAwait(false);
        foreach (var change in changes.Where(c => c.Item.Family == "subscription"))
            await MembersAsync(change.Item, change.Delete, token).ConfigureAwait(false);
    }

    internal static string MemberDigest(string name, int version, string? correlation) =>
        Digest(Json(new { name, version, correlation }));

    private async Task MembersAsync(WorkflowRecord record, bool deleted, CancellationToken token)
    {
        var members = Parse<SubscriptionRegistration>(record.Payload).Interests
            .SelectMany(i => i.Members.Select(m => new
            {
                name = m.EventName, m.Version, i.Correlation,
                hash = MemberDigest(m.EventName, m.Version, i.Correlation)
            }));
        await using var command = Command($"""
            delete {prefix}orcacore_subscription_members where instance_id=@id;
            insert {prefix}orcacore_subscription_members(instance_id,ordinal,event_name,version,correlation,lookup_digest)
            select @id,convert(int,m.[key]),v.name,v.version,v.correlation,convert(binary(32),v.digest,2)
            from openjson(@members) m cross apply openjson(m.value) with
                (name nvarchar(max),version int,correlation nvarchar(max),digest varchar(64) '$.hash') v;
            """);
        command.Parameters.AddWithValue("@id", record.Instance!.Value);
        command.Parameters.Add(TextParameter("@members", deleted ? "[]" : Json(members)));
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    // The common grant holds the shared budget until commit. Binding the payload
    // directly avoids embedding it in a second, much larger JSON document. Keep
    // the general writer for other shapes and for pages with many records.
    private bool SmallAdmission(List<Change> changes) =>
        distributedAdmission && changes.Count <= 4 && changes.All(c => !c.Delete &&
            (c.Item.Family is "checkpoint" or "summary" or "projection" ||
             c.Item.Family == "outbox" && c.Prior is null));

    private async Task WriteAdmissionRecordAsync(Change change, CancellationToken token)
    {
        var item = change.Item;
        var outbox = item.Family == "outbox";
        var columns = outbox ? """
            ,due_at,claimed_until,worker_turn,generation,attempt,recipient_id,subscription_id,worker_instance,writer_key,destination
            """ : "";
        var values = outbox ? ",@due,@until,@turn,@generation,@attempt,@recipient,@subscription,@worker,@writer,@destination" : "";
        var statement = change.Prior.HasValue
            ? $"""
                update {prefix}orcacore_workflow_records
                set revision=revision+1,instance_id=@instance,record_id=@id,state=@state,lane=@lane,payload_json=@payload
                where family=@family and key_digest=hashbytes('SHA2_256',@key) and revision=@prior;
                """
            : $"""
                insert {prefix}orcacore_workflow_records
                    (family,key_digest,key_text,instance_id,record_id,state,lane,payload_json{columns})
                values (@family,hashbytes('SHA2_256',@key),@key,@instance,@id,@state,@lane,@payload{values});
                """;
        await using var command = Command(statement + " if @@rowcount<>1 throw 51000,'Stale workflow record revision.',1;");
        void Add(string name, SqlDbType type, object? value, int size = 0) =>
            command.Parameters.Add(name, type, size).Value = value ?? DBNull.Value;
        Add("@family", SqlDbType.VarChar, item.Family, 20);
        Add("@key", SqlDbType.NVarChar, item.Key, -1);
        Add("@payload", SqlDbType.NVarChar, item.Payload, -1);
        Add("@instance", SqlDbType.UniqueIdentifier, item.Instance);
        Add("@id", SqlDbType.UniqueIdentifier, item.Id);
        Add("@state", SqlDbType.Int, item.State);
        Add("@lane", SqlDbType.NVarChar, item.Lane, -1);
        if (change.Prior is { } prior) Add("@prior", SqlDbType.BigInt, prior);
        if (outbox)
        {
            Add("@due", SqlDbType.DateTimeOffset, item.Due);
            Add("@until", SqlDbType.DateTimeOffset, item.Until);
            Add("@turn", SqlDbType.BigInt, item.Turn);
            Add("@generation", SqlDbType.BigInt, item.Generation);
            Add("@attempt", SqlDbType.Int, item.Attempt);
            Add("@recipient", SqlDbType.UniqueIdentifier, item.Recipient);
            Add("@subscription", SqlDbType.UniqueIdentifier, item.Subscription);
            Add("@worker", SqlDbType.UniqueIdentifier, item.Worker);
            Add("@writer", SqlDbType.NVarChar, item.Writer, -1);
            Add("@destination", SqlDbType.NVarChar, item.Destination, -1);
        }
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private async Task WriteChangesAsync(List<Change> changes, CancellationToken token)
    {
        await using var command = Command($"""
            declare @rows table(
                pos int primary key, family varchar(20) collate Latin1_General_100_BIN2, digest binary(32),
                key_text nvarchar(max), prior bigint, removed bit, instance_id uniqueidentifier, record_id uniqueidentifier,
                state int, lane nvarchar(max), due_at datetimeoffset(7), claimed_until datetimeoffset(7),
                worker_turn bigint, generation bigint, attempt int, timer_attempt uniqueidentifier,
                recipient_id uniqueidentifier, subscription_id uniqueidentifier, worker_instance uniqueidentifier,
                writer_key nvarchar(max), destination nvarchar(max), route_digest binary(32), start_digest binary(32),
                acceptance bigint, payload_json nvarchar(max));
            insert @rows
            select convert(int,c.[key]),v.family,hashbytes('SHA2_256',v.key_text),v.key_text,v.prior,v.removed,
                v.instance_id,v.record_id,v.state,v.lane,v.due_at,v.claimed_until,v.worker_turn,v.generation,v.attempt,
                v.timer_attempt,v.recipient_id,v.subscription_id,v.worker_instance,v.writer_key,v.destination,
                convert(binary(32),v.route_digest,2),convert(binary(32),v.start_digest,2),v.acceptance,v.payload_json
            from openjson(@changes) c cross apply openjson(c.value) with (
                family varchar(20) '$.item.family',key_text nvarchar(max) '$.item.key',prior bigint,removed bit '$.delete',
                instance_id uniqueidentifier '$.item.instance',record_id uniqueidentifier '$.item.id',
                state int '$.item.state',lane nvarchar(max) '$.item.lane',due_at datetimeoffset(7) '$.item.due',
                claimed_until datetimeoffset(7) '$.item.until',worker_turn bigint '$.item.turn',generation bigint '$.item.generation',
                attempt int '$.item.attempt',timer_attempt uniqueidentifier '$.item.timerAttempt',
                recipient_id uniqueidentifier '$.item.recipient',subscription_id uniqueidentifier '$.item.subscription',
                worker_instance uniqueidentifier '$.item.worker',writer_key nvarchar(max) '$.item.writer',
                destination nvarchar(max) '$.item.destination',route_digest varchar(64) '$.item.route',
                start_digest varchar(64) '$.item.start',acceptance bigint '$.item.acceptance',
                payload_json nvarchar(max) '$.item.payload') v;
            declare @changed int=0;
            if exists(select 1 from @rows where removed=1)
            begin
                delete r from @rows x inner loop join {prefix}orcacore_workflow_records r
                    on r.family=x.family and r.key_digest=x.digest and r.revision=x.prior
                    where x.removed=1;
                set @changed=@@rowcount;
            end;
            if exists(select 1 from @rows where removed=0 and prior is not null)
            begin
                update r set revision=r.revision+1,instance_id=x.instance_id,record_id=x.record_id,state=x.state,
                    lane=x.lane,due_at=x.due_at,claimed_until=x.claimed_until,worker_turn=x.worker_turn,
                    generation=x.generation,attempt=x.attempt,timer_attempt=x.timer_attempt,recipient_id=x.recipient_id,
                    subscription_id=x.subscription_id,worker_instance=x.worker_instance,writer_key=x.writer_key,
                    destination=x.destination,route_digest=x.route_digest,start_digest=x.start_digest,
                    acceptance=x.acceptance,payload_json=x.payload_json
                from @rows x inner loop join {prefix}orcacore_workflow_records r
                    on r.family=x.family and r.key_digest=x.digest and r.revision=x.prior
                    where x.removed=0;
                set @changed=@changed+@@rowcount;
            end;
            if exists(select 1 from @rows where prior is null)
            begin
                insert {prefix}orcacore_workflow_records
                    (family,key_digest,key_text,instance_id,record_id,state,lane,due_at,claimed_until,worker_turn,generation,
                     attempt,timer_attempt,recipient_id,subscription_id,worker_instance,writer_key,destination,
                     route_digest,start_digest,acceptance,payload_json)
                select family,digest,key_text,instance_id,record_id,state,lane,due_at,claimed_until,worker_turn,generation,
                    attempt,timer_attempt,recipient_id,subscription_id,worker_instance,writer_key,destination,
                    route_digest,start_digest,acceptance,payload_json
                from @rows where prior is null order by pos;
                set @changed=@changed+@@rowcount;
            end;
            if @changed<>@expected throw 51000,'Stale workflow record revision.',1;
            """);
        command.Parameters.Add(TextParameter("@changes", Json(changes)));
        command.Parameters.AddWithValue("@expected", changes.Count);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }
}
