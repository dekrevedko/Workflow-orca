using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
sealed partial class Lab
{
    readonly DurableWorkflowDefinition<string,string> sample =
        Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(v=>v).End(x=>x.Value).Build();
    record Row(string name,string text,double calls,double us,double cpu,double reads,double compiles,double compileUs);
    async Task<Dictionary<string,Row>> Stats(DbConnection c){
        if(!pg)await Exec(c,"exec sys.sp_query_store_flush_db");
        await using var q=Cmd(c, pg?"""
            select queryid::text,query,calls,total_exec_time*1000,0,shared_blks_hit+shared_blks_read,plans,total_plan_time*1000
            from pg_stat_statements where dbid=(select oid from pg_database where datname=current_database())
            and query not ilike '%pg_stat_statements%' and query not ilike '%pg_stat_wal%'
        """:"""
            select q.query_id, t.query_sql_text, sum(r.count_executions),
              sum(r.avg_duration*r.count_executions),sum(r.avg_cpu_time*r.count_executions),
              sum(r.avg_logical_io_reads*r.count_executions),q.count_compiles,q.avg_compile_duration*q.count_compiles
            from sys.query_store_runtime_stats r
            join sys.query_store_plan p on p.plan_id=r.plan_id
            join sys.query_store_query q on q.query_id=p.query_id
            join sys.query_store_query_text t on t.query_text_id=q.query_text_id
            where t.query_sql_text not like '%query_store_runtime_stats%' and t.query_sql_text not like '%dm_io_virtual_file_stats%'
            group by q.query_id,t.query_sql_text,q.count_compiles,q.avg_compile_duration
        """);
        var res=new Dictionary<string,Row>();
        await using var rd=await q.ExecuteReaderAsync();
        while(await rd.ReadAsync()){
            double Num(int i)=>rd.IsDBNull(i)?0:Convert.ToDouble(rd.GetValue(i));
            string id=rd.GetValue(0).ToString()!;
            res[id]=new Row(id,rd.GetString(1),Num(2),Num(3),Num(4),Num(5),Num(6),Num(7));
        }
        return res;
    }
    async Task<long[]> Writes(DbConnection c){
        await using var q=Cmd(c,pg?"select wal_write,wal_sync,wal_bytes from pg_stat_wal":
        "select num_of_writes,io_stall_write_ms,num_of_bytes_written, (select wait_time_ms from sys.dm_os_wait_stats where wait_type='WRITELOG'), (select waiting_tasks_count from sys.dm_os_wait_stats where wait_type='WRITELOG'), (select sum(wait_time_ms) from sys.dm_os_wait_stats where wait_type like 'LCK[_]M[_]%'), (select sum(cntr_value) from sys.dm_os_performance_counters where instance_name=db_name() and counter_name='Log Flushes/sec') from sys.dm_io_virtual_file_stats(db_id(),null) where file_id=2");
        await using var r=await q.ExecuteReaderAsync();
        await r.ReadAsync();return Enumerable.Range(0,r.FieldCount).Select(i=>r.IsDBNull(i)?-1L:Convert.ToInt64(r.GetValue(i))).ToArray();
    }
    internal async Task Profile(string[] modes){
        using var observer=new Wire();
        await using var c=await Connect();
        if(!pg)await Exec(c,$"alter database [{database}] set query_store = on (operation_mode=read_write,query_capture_mode=all)");

        int seq=0;
        using var proc=Process.GetCurrentProcess();
        foreach(string mode in modes){
            AppDomain.CurrentDomain.SetData("action",mode);
            await using var root=await Worker("writer");
            var workflow=root.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(sample.Reference);
            var events=root.GetRequiredService<IWorkflowEventStore>();
            var count=int.Parse(Environment.GetEnvironmentVariable("SIZE")??"12");
            var checks=new List<Func<Task>>();
            var times=new List<double>();
            var outputs=new List<double>();
            double? cold=null;
            var track=new List<object>();
            var ids=new HashSet<Guid>();
            int now=-1;
            async Task Run(){
                var id=++seq;
                var i=id.ToString().PadRight(mode.Contains("large")?12288:8,'x');
                var key=StartIdempotencyKey.Create("point"+id);
                var ts=Stopwatch.GetTimestamp();
                var h=(await workflow.StartOrGetAsync(i,key,token)).GetHandleOrThrow();
                var handle=Stopwatch.GetElapsedTime(ts).TotalMilliseconds;
                cold??=handle;
                Require(await h.WaitForOutputAsync(token)==i,"output");
                if(now>=0){
                    times.Add(handle);
                    outputs.Add(Stopwatch.GetElapsedTime(ts).TotalMilliseconds);
                }
                Require(ids.Add(h.InstanceId.Value),"duplicate");
                checks.Add(async ()=>{
                    Require(await h.WaitForOutputAsync(token)==i,"output");
                    var same=(await workflow.StartOrGetAsync(i,key,token)).GetHandleOrThrow();
                    Require(h.InstanceId.Value==same.InstanceId.Value,"retry");
                    var tail=await events.LoadTailAsync(new WorkflowStreamId(h.InstanceId),StreamVersion.Empty,token);
                    Require(tail.OfType<WorkflowTerminalEvent>().Count()==1,"terminal");
                });
            }
            for(int j=0;j<3;j++)await Run();
            var b=await Stats(c);var wb=await Writes(c);
            observer.Reset();
            StartProbe.Sink=(name,sql,ms)=>{lock(track)track.Add(new{now,name,sql,ms});};
            var allocated=GC.GetTotalAllocatedBytes(true);
            var cpu=proc.TotalProcessorTime;
            var clock=Stopwatch.StartNew();
            for(now=0;now<count;now++)await Run();
            clock.Stop(); StartProbe.Sink=null;
            allocated=GC.GetTotalAllocatedBytes(true)-allocated;
            var cpuMs=(proc.TotalProcessorTime-cpu).TotalMilliseconds;
            var we=await Writes(c);var e=await Stats(c);
            var rows=e.Values.Select(x=>{
                var a=b.GetValueOrDefault(x.name)??new Row("","",0,0,0,0,0,0);
                return new Row(x.name,x.text,x.calls-a.calls,x.us-a.us,x.cpu-a.cpu,x.reads-a.reads,x.compiles-a.compiles,x.compileUs-a.compileUs);
            }).Where(r=>r.calls!=0||r.compiles!=0).ToArray();
            foreach(var check in checks)await check();
            var data=new {wire=observer.Read(),mode,pg,Log,count,cold,outputs,allocated,times,track,rows,cpuMs,elapsed=clock.Elapsed.TotalMilliseconds,writes=we.Zip(wb,(m,n)=>m-n),verified=checks.Count};
            File.WriteAllText((pg?"pg":"sql")+"-"+mode+".json",JsonSerializer.Serialize(data));
            Console.WriteLine($"DONE {mode} {clock.Elapsed.TotalMilliseconds/count:F2}ms per start {track.Count/(double)count} traced");
        }
    }
}