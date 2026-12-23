// Disposable two-host provider experiment. While start A holds a real transaction,
// can a second host finish B? Then check that matching keys converge.
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

var provider=args[0];
var pg=provider=="PostgreSql";
await using IDatabaseContainer db = pg ? new PostgreSqlBuilder("postgres:17-alpine").Build()
    : new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
await db.StartAsync();
var cs=db.GetConnectionString();
await using DbConnection monitor=pg?new NpgsqlConnection(cs):new SqlConnection(cs);
await monitor.OpenAsync();
int serial=0;
for(int round=0;round<3;round++)
    foreach(var phase in new[]{"ensure","append","matching"})await Trial(phase,round);

async Task Trial(string phase,int round)
{
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var token=deadline.Token;
    var schema=$"trial{++serial:D4}";
    if(pg)
    {
        await using var create=monitor.CreateCommand();
        create.CommandText=$"create schema {schema}";
        await create.ExecuteNonQueryAsync(token);
    }
    var flow=Workflow.Durable<int>(DefinitionId.New(),DefinitionVersion.Initial)
        .Init<int>(v=>v).End(x=>x.Value).Build();
    IHost Make(bool setup)
    {
        var b=Host.CreateEmptyApplicationBuilder(null);
        if(pg)b.Services.AddOrcaCorePostgreSqlDurableProvider(new(cs,schema));
        else b.Services.AddOrcaCoreSqlServerDurableProvider(new(cs,schema));
        if(!setup)
        {
            b.Services.AddSingleton<IMessageDispatcher,Lifecycle>();
            b.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions{
                StructuredExecution=new(){MaxConcurrentExecutionPathsPerInstance=1,StepThrottles=[]},
                ResourcePools=new(){PartitionId=ResourceGovernancePartitionId.Create("lab"),Pools=[]}
            }).AddWorkflow(flow);
        }
        return b.Build();
    }
    using(var setup=Make(true)){await setup.StartAsync(token);await setup.StopAsync(token);}
    using var a=Make(false);
    using var b=Make(false);
    // Foreground starts only, using separate DI stores and no hosted worker.
    var aHandle=a.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
    var bHandle=b.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
    var same=phase=="matching";
    var keyA=StartIdempotencyKey.Create("a");
    var keyB=StartIdempotencyKey.Create(same?"a":"b");
    var entered=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int winner=0;
    async Task Pause(string point,DbConnection source)
    {
        if(point!=(phase=="ensure"?"ensure":"append")||Interlocked.Exchange(ref winner,1)!=0)return;
        int sid=source is SqlConnection sql?sql.ServerProcessId:((NpgsqlConnection)source).ProcessID;
        entered.SetResult(sid);
        await resume.Task.WaitAsync(TimeSpan.FromSeconds(4),token);
    }
    AppDomain.CurrentDomain.SetData("barrier",(Func<string,DbConnection,Task>)Pause);
    async Task<InstanceId> StartA()=>(await aHandle.StartOrGetAsync(11,keyA,token)).GetHandleOrThrow().InstanceId;
    async Task<InstanceId> StartB()=>(await bHandle.StartOrGetAsync(same?11:22,keyB,token)).GetHandleOrThrow().InstanceId;
    var first=StartA();
    Task<InstanceId> second;
    string? observed=null;
    long ms;
    try
    {
        var reached=await Task.WhenAny(entered.Task,first);
        if(reached==first){await first;throw new Exception("Missing barrier");}
        int sid=await entered.Task;
        await using var check=monitor.CreateCommand();
        check.CommandTimeout=2;
        check.CommandText=pg
          ? $"select wait_event_type||'/'||wait_event from pg_stat_activity where {sid}=any(pg_blocking_pids(pid)) limit 1"
          : $"select top 1 concat(wait_type,'/',left(wait_resource,3)) from sys.dm_exec_requests where blocking_session_id={sid}";
        var timer=Stopwatch.StartNew();
        second=StartB();
        while(!second.IsCompleted && timer.ElapsedMilliseconds<2500)
        {
            observed=await check.ExecuteScalarAsync(token) as string;
            if(!string.IsNullOrEmpty(observed))break;
            await Task.Delay(10,token);
        }
        if(second.IsCompleted){await second;observed="completed";}
        ms=timer.ElapsedMilliseconds;
    }
    finally
    {
        resume.TrySetResult();
        AppDomain.CurrentDomain.SetData("barrier",null);
    }
    var values=await Task.WhenAll(first,second);
    var distinct=values.Distinct().ToArray();
    if(distinct.Length!=(same?1:2))throw new InvalidDataException("Binding cardinality");
    var facts=b.Services.GetRequiredService<IWorkflowEventStore>();
    var bindings=b.Services.GetRequiredService<IWorkflowStartIdempotencyStore>();
    foreach(var item in new[]{(keyA,values[0]),(keyB,values[1])})
    {
        if(!(await bindings.GetStartedAsync(item.Item1.Value,token)).Value.InstanceId.Equals(item.Item2))throw new InvalidDataException("Wrong binding");
        var tail=await facts.LoadTailAsync(new WorkflowStreamId(item.Item2), StreamVersion.Empty,token);
        _=tail.OfType<WorkflowTerminalEvent>().Single();
    }
    if(!(await StartB()).Equals(values[1]))throw new InvalidDataException("Retry changed instance");
    Console.WriteLine("PAIR "+JsonSerializer.Serialize(new {provider,round,phase,observed,ms,instances=distinct.Length}));
    if(observed==null)throw new InvalidDataException("Unresolved wait");
}
Console.WriteLine("PAIRS VERIFIED");
sealed class Lifecycle : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token)=>
        Task.FromResult(DispatchResult.Success);
}
