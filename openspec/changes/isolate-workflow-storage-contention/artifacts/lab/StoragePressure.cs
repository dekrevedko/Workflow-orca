using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;

sealed partial class Lab
{
    // The same workflow always settles at state 0. Only its prior step count varies.
    readonly DurableWorkflowDefinition<int,int> archive = Workflow.Durable<int>(DefinitionId.New(),DefinitionVersion.Initial)
        .Init<int>(v=>v).While(state=>state.Value>0, body=>body.Then<Reduce>()).End(state=>state.Value).Build();
    sealed class Reduce : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken ct)
        {
            context.ReplaceState(context.State-1);
            return new(new StepResult.Completed());
        }
    }

    internal async Task Pressure(string phase, bool smoke)
    {
        int iterations=smoke?3:32;
        int length=phase=="history" ? (smoke?4:64) : 1;
        int streams=smoke?3:17;
        int eligible=phase=="pressure" ? streams-1 : 1;
        Log["historySteps"]=length;
        Log["incompleteStreams"]=streams;
        Log["eligibleStreams"]=eligible;
        Log["stage"]="seed";
        await using var control=await Connect();
        await using var root=await Worker("writer");
        await using var tiny=await Worker("producer",1);
        var runtime=root.GetRequiredService<DurableWorkflowRuntime>();
        var events=root.GetRequiredService<IWorkflowEventStore>();
        var outbox=root.GetRequiredService<IWorkflowOutboxStore>();
        var bindings=root.GetRequiredService<IWorkflowStartIdempotencyStore>();
        var registry=root.GetRequiredService<IWorkflowDefinitionRegistry>();
        var point=registry.GetRequiredHandle(flow.Reference);
        var job=tiny.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(work.Reference);
        var pump=root.GetRequiredService<DurableContinuationPump>();
        OutboxClaimRequest Request(int n) => new(n,DateTimeOffset.UtcNow,TimeSpan.FromMinutes(5))
        {
            Capabilities=runtime.Capabilities, KindSelector=OutboxKindSelector.Including(OutboxKinds.Continue)
        };
        async Task Capture(string key, InstanceId id)
        {
            var binding=(await bindings.GetStartedAsync(key,token)).Value;
            Require(binding.InstanceId.Equals(id),"start row mismatch");
            expected.Add(new(key,id.Value,binding.InputFingerprint,false));
        }
        var retained=(await registry.GetRequiredHandle(archive.Reference)
            .StartOrGetAsync(length,StartIdempotencyKey.Create("archive"),token)).GetHandleOrThrow();
        for(int i=0;i<=length+1 && (await retained.GetSnapshotAsync(token)).Status!=WorkflowInstanceStatus.Completed;i++)
            await runtime.DriveAsync(retained.InstanceId,token);
        Require(await retained.GetOutputAsync(token) is WorkflowOutputResult<int>.Available { Output:0 },"archive did not end at fixed state");
        await Capture("archive",retained.InstanceId);
        var target=(await point.StartOrGetAsync(11,StartIdempotencyKey.Create("target"),token)).GetHandleOrThrow();
        await Capture("target",target.InstanceId);
        // Only terminal workflows exist at this point. Discharge their stale signals
        // before introducing the real pending work used to measure queue depth.
        int stale=0;
        for(int i=0;i<1024;i++)
        {
            var done=await outbox.ClaimAsync(Request(8),token);
            if(done.Count==0)break;
            foreach(var r in done)
            {
                Require(await outbox.MarkAsync(r.OutboxRecordId,r.DispatchAttempt,OutboxRecordState.Dispatched,token),
                    "stale terminal signal lost");
                stale++;
            }
        }
        Require((await outbox.ClaimAsync(Request(1),token)).Count==0,"incomplete seed drain");
        Log["retainedSignals"]=stale;
        var active=new List<WorkflowInstanceHandle<int>>();
        for(int i=0;i<streams;i++)
        {
            var key="pending"+i;
            var h=(await job.StartOrGetAsync(i,StartIdempotencyKey.Create(key),token)).GetHandleOrThrow();
            Require((await h.GetSnapshotAsync(token)).Status!=WorkflowInstanceStatus.Completed,"seed was not suspended at admission");
            await Capture(key,h.InstanceId);
            active.Add(h);
        }
        var held=await outbox.ClaimAsync(Request(streams-eligible),token);
        Require(held.Count==streams-eligible,"wrong held depth");
        var excluded=held.Select(r=>DurableContinuationSignal.Deserialize(r.Payload).InstanceId.Value).ToHashSet();
        Require(excluded.Count==held.Count,"duplicate held stream");
        Log["heldStreams"]=excluded.Count;
        var stream=new WorkflowStreamId(target.InstanceId);
        var initial=await events.LoadTailAsync(stream,StreamVersion.Empty,token);
        var after = new StreamVersion(initial.Count-1);
        var before=await Footprint(control);
        Log["before"]=before;
        long claimBytes=0;
        async Task Claim()
        {
            var item=(await outbox.ClaimAsync(Request(1),token)).Single();
            var id=DurableContinuationSignal.Deserialize(item.Payload).InstanceId.Value;
            Require(!excluded.Contains(id) && active.Any(h=>h.InstanceId.Value==id),"held head or unrelated work claimed");
            claimBytes+=item.Payload.Length;
            Require(await outbox.ReleaseAsync(item.OutboxRecordId,item.DispatchAttempt,token),"claim did not release");
        }
        async Task Read()
        {
            var tail=await events.LoadTailAsync(stream,after,token);
            Require(tail.Count==1 && tail[0].InstanceId.Equals(target.InstanceId) && tail[0] is WorkflowTerminalEvent,"wrong point tail");
        }
        if (!pg)
        {
            // Enable complete capture only on this freshly created lab database.
            await Exec(control,$"alter database [{database}] set query_store = on (operation_mode=read_write, query_capture_mode=all)");
            Log["counterSource"]="Query Store with boundary flush";
        }
        await Read();
        await Claim();
        claimBytes=0;
        await Measure("pointTail",iterations,control, _=>Read(),[target.InstanceId.Value]);
        await Measure("headClaimRelease",iterations,control,_=>Claim(),[]);
        Log["claimedPayloadBytes"]=claimBytes;
        var ids=new List<InstanceId>();
        var allowed=new HashSet<Guid>();
        await Measure("start",iterations,control,async i=>
        {
            var h=(await point.StartOrGetAsync(i,StartIdempotencyKey.Create("point"+i),token)).GetHandleOrThrow();
            ids.Add(h.InstanceId);
            allowed.Clear();
            allowed.Add(h.InstanceId.Value);
        },allowed);
        Require(ids.Distinct().Count()==iterations,"start cardinality mismatch");
        for(int i=0;i<iterations;i++)await Capture("point"+i,ids[i]);
        Log["after"]=await Footprint(control);
        Log["stage"]="plan";
        Log["tailPlan"]=await Plan(control,target.InstanceId.Value,initial.Count-1);
        Log["stage"]="stale-holders";
        foreach(var item in held)
            Require(await outbox.ReleaseAsync(item.OutboxRecordId,item.DispatchAttempt,token),"held release failed");
        // Multiple signals may belong to one stream. Do not claim a stale-holder
        // win until the exact same record has a newer live attempt.
        var staleById=held.ToDictionary(item=>item.OutboxRecordId);
        for(int pass=0;pass<4 && staleById.Count>0;pass++)
        {
            var all=await outbox.ClaimAsync(Request(streams+iterations),token);
            var resumed=all.Where(r=>active.Any(h=>h.InstanceId.Value==r.ClaimedStreamId)).ToArray();
            Require(resumed.Length==streams && resumed.Select(r=>r.ClaimedStreamId).Distinct().Count()==streams,
                "failed to re-admit one claim per stream");
            foreach(var item in all)
            {
                if(staleById.Remove(item.OutboxRecordId,out var old))
                {
                    Require(item.DispatchAttempt>old.DispatchAttempt,"old attempt was reused");
                    Require(!await outbox.ReleaseAsync(old.OutboxRecordId,old.DispatchAttempt,token),
                        "retired holder settled newer work");
                }
                Require(await outbox.ReleaseAsync(item.OutboxRecordId,item.DispatchAttempt,token),"successor failed to release");
            }
        }
        Require(staleById.Count==0,"did not observe every successor");
        Log["staleRejects"]=held.Count;
        Log["stage"]="drain";
        for(int i=0;i<512 && await pump.PumpOnceAsync(Request(8),token)>0;i++) { }
        Require((await outbox.ClaimAsync(Request(streams),token)).Count==0,"work left after drain");
        for(int i=0;i<active.Count;i++)
            Require(await active[i].GetOutputAsync(token) is WorkflowOutputResult<int>.Available v && v.Output==i,
                "wrong recovered output");
    }

    async Task<object> Footprint(DbConnection control)
    {
        await using var q=Cmd(control,pg
            ? "select count(*),sum(pg_column_size(payload))::bigint from study.orcacore_events"
            : "select count_big(*),sum(convert(bigint,datalength(payload))) from study.orcacore_stream_events");
        await using var r=await q.ExecuteReaderAsync(token);
        await r.ReadAsync(token);
        return new {eventRows=r.GetInt64(0),storedEventPayloadBytes=r.GetInt64(1)};
    }

    async Task<Dictionary<string,long>> DatabaseCounters(DbConnection control, bool before)
    {
        // Cached plans can disappear during history tests. Query Store keeps statement
        // counts across plan eviction. Sum active and persisted intervals by execution count.
        // Stabilize each snapshot outside the timed region. Sample physical log I/O
        // inside the two flushes, so the explicit collector writes are excluded.
        async Task<long> LogBytes()
        {
            await using var q=Cmd(control,"""
                select sum(num_of_bytes_written) from sys.dm_io_virtual_file_stats(db_id(),null)
                where file_id in (select file_id from sys.database_files where type=1)
                """);
            return (long)(await q.ExecuteScalarAsync(token) ?? throw new InvalidDataException("no log stats"));
        }
        var logBytes=!pg && !before ? await LogBytes() : 0;
        if (!pg) await Exec(control,"exec sys.sp_query_store_flush_db");
        var sql=pg ? """
            select sum(calls)::bigint as calls,sum(rows)::bigint as rows,
                   sum(shared_blks_hit)::bigint as shared_hits, sum(shared_blks_read)::bigint as shared_reads,
                   sum(shared_blks_dirtied)::bigint as shared_dirtied, sum(shared_blks_written)::bigint as shared_writes,
                   sum(wal_bytes)::bigint as wal_bytes
            from pg_stat_statements
            where dbid=(select oid from pg_database where datname=current_database())
                and query ilike '%orcacore%' and query not ilike '%pg_stat_statements%'
            """ : """
            select sum(r.count_executions) as calls,
                   convert(bigint,round(sum(r.avg_rowcount*r.count_executions),0)) as rows,
                   convert(bigint,round(sum(r.avg_logical_io_reads*r.count_executions),0)) as logical_reads,
                   convert(bigint,round(sum(r.avg_physical_io_reads*r.count_executions),0)) as physical_reads,
                   convert(bigint,round(sum(r.avg_logical_io_writes*r.count_executions),0)) as logical_writes
            from sys.query_store_runtime_stats r
            join sys.query_store_plan p on p.plan_id=r.plan_id
            join sys.query_store_query q on q.query_id=p.query_id
            join sys.query_store_query_text t on t.query_text_id=q.query_text_id
            where t.query_sql_text like '%orcacore%' and t.query_sql_text not like '%query_store_runtime_stats%'
            """;
        await using var command=Cmd(control,sql);
        await using var row=await command.ExecuteReaderAsync(token);
        await row.ReadAsync(token);
        var result=Enumerable.Range(0,row.FieldCount).ToDictionary(i=>row.GetName(i), i=>row.IsDBNull(i)?0L:row.GetInt64(i));
        await row.CloseAsync();
        if (!pg) result["log_file_bytes"]=before ? await LogBytes() : logBytes;
        return result;
    }

    async Task Measure(string name,int count,DbConnection control,Func<int,Task> operation,HashSet<Guid> allowed)
    {
        Log["stage"]=name;
        var times=new List<double>();
        var decoded=new Dictionary<Guid,long>();
        int payloads=0;
        long unrelated=0,decodedCharacters=0;
        await using var sampler=await Connect();
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        var waits=new Dictionary<string,int>();
        int polls=0;
        async Task ObserveWaits()
        {
            var sql=pg ? """
                select wait_event_type||'/'||wait_event from pg_stat_activity
                where datname=current_database() and application_name='writer' and state='active'
                    and wait_event is not null and wait_event_type not in ('Client','Activity')
                """ : """
                select r.wait_type from sys.dm_exec_requests r join sys.dm_exec_sessions s on r.session_id=s.session_id
                where r.database_id=db_id() and s.program_name='writer' and r.wait_type is not null
                """;
            await using var command=Cmd(sampler,sql);
            while(!stop.IsCancellationRequested)
            {
                await using(var reader=await command.ExecuteReaderAsync(token))
                {
                    while(await reader.ReadAsync(token))
                    {
                        var wait=reader.GetString(0);
                        waits[wait]=waits.GetValueOrDefault(wait)+1;
                    }
                }
                polls++;
                await Task.Delay(10,token);
            }
        }
        var start=await DatabaseCounters(control,true);
        var watching=ObserveWaits();
        using var process=Process.GetCurrentProcess();
        var cpu=process.TotalProcessorTime;
        var allocated=GC.GetTotalAllocatedBytes();
        var elapsed=Stopwatch.StartNew();
        AppDomain.CurrentDomain.SetData("storage_payload",(Action<Guid,int>)((id,size)=>
        {
            lock(decoded)
            {
                decoded[id]=decoded.GetValueOrDefault(id)+size;
                payloads++;
            }
        }));
        try
        {
            for(int i=0;i<count;i++)
            {
                var t=Stopwatch.GetTimestamp();
                await operation(i);
                times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                // The returned handle identifies this invocation. Never allow the
                // preceding start's stream to satisfy the next start's check.
                lock(decoded)
                {
                    unrelated+=decoded.Where(p=>!allowed.Contains(p.Key)).Sum(p=>p.Value);
                    decodedCharacters+=decoded.Values.Sum();
                    decoded.Clear();
                }
            }
        }
        finally
        {
            elapsed.Stop();
            AppDomain.CurrentDomain.SetData("storage_payload",null);
            stop.Cancel();
            await watching;
        }
        var allocatedBytes=GC.GetTotalAllocatedBytes()-allocated;
        var cpuMs=(process.TotalProcessorTime-cpu).TotalMilliseconds;
        var end=await DatabaseCounters(control,false);
        var deltas=end.ToDictionary(p=>p.Key,p=>p.Value-start[p.Key]);
        Require(decoded.Count==0,"event observed outside measurement");
        double Rank(double p)=>times.Order().ElementAt((int)Math.Ceiling(times.Count*p)-1);
        Log[name]=new {count,elapsedMs=elapsed.Elapsed.TotalMilliseconds,times,p95=Rank(.95),p99=Rank(.99),cpuMs,allocatedBytes,
            polls,waits,db=deltas,decodedEvents=payloads,decodedCharacters,unrelatedCharacters=unrelated,scope="invocation"};
        Require(unrelated==0,"unrelated event payload decoded");
        Require(name!="pointTail" || payloads==count,"point tail did not decode exactly the requested event");
        Require(deltas["calls"]>0 && deltas.Values.All(v=>v>=0),"statement counters unavailable or reset during measurement");
    }

    async Task<object> Plan(DbConnection db,Guid id,long after)
    {
        // Replay the actual provider tail statement with a typed parameter and suppress
        // SQL text, predicates, constants and parameter lists from the returned plan.
        var sql=pg ? """
            explain (analyze, buffers, format json)
            select event_type,payload from study.orcacore_events
            where stream_id=@id and version>@after order by version
            """ : """
            declare @head bigint=coalesce((select stream_version
                from [study].orcacore_stream_heads with (repeatableread) where instance_id=@id),0);
            select @head;
            select stream_version,event_type,payload from [study].orcacore_stream_events
            where instance_id=@id and stream_version>@after and stream_version<=@head order by stream_version;
            """;
        if(!pg)await Exec(db,"set statistics xml on");
        var nodes=new List<object>();
        await using var query=Cmd(db,sql);
        foreach(var p in new (string name,object value)[]{("id",id),("after",after)})
        {
            var parameter=query.CreateParameter();
            parameter.ParameterName=p.name;
            parameter.Value=p.value;
            query.Parameters.Add(parameter);
        }
        await using(var reader=await query.ExecuteReaderAsync(token))
        {
            do
            {
                while(await reader.ReadAsync(token))
                {
                    if(pg)
                    {
                        using var plan=JsonDocument.Parse(reader.GetString(0));
                        void Visit(JsonElement e)
                        {
                            var allow=new[]{"Node Type","Relation Name","Index Name","Actual Rows","Actual Loops",
                                "Rows Removed by Filter","Shared Hit Blocks","Shared Read Blocks","Shared Dirtied Blocks","Shared Written Blocks"};
                            nodes.Add(e.EnumerateObject().Where(p=>allow.Contains(p.Name)).ToDictionary(p=>p.Name,p=>p.Value.Clone()));
                            if(e.TryGetProperty("Plans",out var children))foreach(var c in children.EnumerateArray())Visit(c);
                        }
                        Visit(plan.RootElement[0].GetProperty("Plan"));
                    }
                    else if(reader.FieldCount==1 && reader.GetName(0).Contains("Showplan",StringComparison.OrdinalIgnoreCase))
                    {
                        var doc=XDocument.Parse(reader.GetString(0));
                        var ns=doc.Root!.Name.Namespace;
                        foreach(var op in doc.Descendants(ns+"RelOp"))
                        {
                            var data=op.Element(ns+"RunTimeInformation")?.Elements(ns+"RunTimeCountersPerThread").ToArray()??[];
                            var obj=op.Elements().Elements(ns+"Object").FirstOrDefault();
                            long Sum(string key)=>data.Sum(e=>(long?)e.Attribute(key)??0);
                            nodes.Add(new {operation=(string?)op.Attribute("PhysicalOp"),table=(string?)obj?.Attribute("Table"),
                                index=(string?)obj?.Attribute("Index"),rows=Sum("ActualRows"),readRows=Sum("ActualRowsRead"),
                                logicalReads=Sum("ActualLogicalReads"),physicalReads=Sum("ActualPhysicalReads")});
                        }
                    }
                }
            } while(await reader.NextResultAsync(token));
        }
        if(!pg)await Exec(db,"set statistics xml off");
        Require(nodes.Count>0,"actual tail plan unavailable");
        return nodes;
    }
}
