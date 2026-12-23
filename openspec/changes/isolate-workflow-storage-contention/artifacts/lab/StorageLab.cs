using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Start = OrcaCore.WorkflowStartResult<OrcaCore.WorkflowInstanceHandle<int>>;

if (args is ["verify"])
{
    var packet = JsonSerializer.Deserialize<Check>(await Console.In.ReadToEndAsync())!;
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var fresh = new Lab(packet.Pg, packet.Cs, packet.Database, stop.Token);
    await fresh.Verify(packet.Expected);
    Console.WriteLine("AUDIT OK");
    return 0;
}

var provider = args[0];
bool pg = provider == "PostgreSql", smoke = args[2] == "smoke";
await using IDatabaseContainer server = pg
    ? new PostgreSqlBuilder("postgres:17-alpine")
        .WithCommand("-c", "shared_preload_libraries=pg_stat_statements").Build()
    : new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
await server.StartAsync();
var cs = server.GetConnectionString();
string[] phases = ["authority", "append", "matching", "conflict", "wait-absent", "wait-existing"];
string[] levels = ["control", "history", "pressure"];
int failures = 0;
for (var round = 1; round <= (smoke || args[1]=="scope" ? 1 : 3); round++)
{
    var jobs = new List<string>();
    if (args[1]=="scope") jobs.Add("history");
    else if (args[1] != "pressure") jobs.AddRange(phases);
    if (args[1] is "pressure" or "all") jobs.AddRange(levels.Skip(round-1).Concat(levels.Take(round-1)));
    foreach (var name in jobs)
    {
        var database = "oc" + Guid.NewGuid().ToString("N")[..12];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var test = new Lab(pg, cs, database, timeout.Token);
        var result = test.Log;
        result["provider"] = provider;
        result["name"] = name;
        result["round"] = round;
        try
        {
            await test.Initialize();
            if (phases.Contains(name)) await test.Pair(name);
            else await test.Pressure(name, smoke);
            await test.Audit();
        }
        catch (Exception ex)
        {
            failures++;
            result["error"] = ex switch
            {
                SqlException sql => "SQL " + sql.Number,
                PostgresException p => "PG " + p.SqlState,
                InvalidDataException check => check.Message,
                _ => ex.GetType().Name
            };
            result["location"] = ex.StackTrace?.Split('\n').FirstOrDefault(s => s.Contains("StorageLab.") || s.Contains("StoragePressure."));
        }
        Console.WriteLine("LAB " + JsonSerializer.Serialize(result));
    }
}
return failures == 0 ? 0 : 1;

record Expected(string Key, Guid Id, string Fingerprint, bool Cancelled);
record Check(bool Pg, string Cs, string Database, Expected[] Expected);

sealed partial class Lab(bool pg, string cs, string database, CancellationToken token)
{
    const string Schema = "study";
    internal Dictionary<string,object?> Log { get; } = new();
    readonly List<Expected> expected = [];
    static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
    string Tagged(string role) => pg
        ? new NpgsqlConnectionStringBuilder(cs) { Database=database, ApplicationName=role }.ConnectionString
        : new SqlConnectionStringBuilder(cs) { InitialCatalog=database, ApplicationName=role }.ConnectionString;

    async Task<DbConnection> Connect(bool admin=false)
    {
        var address = admin ? cs : Tagged("monitor");
        DbConnection c = pg ? new NpgsqlConnection(address) : new SqlConnection(address);
        await c.OpenAsync(token);
        return c;
    }
    static DbCommand Cmd(DbConnection db, string sql, DbTransaction? tx=null)
    {
        var query = db.CreateCommand();
        query.CommandText = sql;
        query.Transaction = tx;
        query.CommandTimeout = 5;
        return query;
    }
    async Task Exec(DbConnection db, string sql, DbTransaction? tx=null)
    {
        await using var query = Cmd(db, sql, tx);
        await query.ExecuteNonQueryAsync(token);
    }
    async Task<object?> Scalar(DbConnection db, string sql)
    {
        await using var query = Cmd(db, sql);
        return await query.ExecuteScalarAsync(token);
    }
    ServiceCollection Provider(string role)
    {
        var services = new ServiceCollection();
        if (pg) services.AddOrcaCorePostgreSqlDurableProvider(new(Tagged(role), Schema));
        else services.AddOrcaCoreSqlServerDurableProvider(new(Tagged(role), Schema));
        return services;
    }

    async Task<ServiceProvider> Worker(string role, int commands=64)
    {
        var services = Provider(role);
        services.AddSingleton<IMessageDispatcher,Lifecycle>().AddSingleton<DynamicWait>().AddSingleton<Noop>().AddSingleton<Reduce>();
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            OperatingPolicy = new() { MaxCommandsPerSegment=commands },
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance=1, StepThrottles=[] },
            ResourcePools = new() { PartitionId=ResourceGovernancePartitionId.Create("lab"), Pools=[] }
        }).AddWorkflow(flow).AddWorkflow(waitFlow).AddWorkflow(work).AddWorkflow(archive);
        var root = services.BuildServiceProvider();
        await root.GetRequiredService<IWorkflowContractCatalog>().InitializeAsync(token);
        return root;
    }
    readonly DurableWorkflowDefinition<int,int> flow =
        Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v=>v).End(x=>x.Value).Build();
    readonly DurableWorkflowDefinition<int,int> waitFlow =
        Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v=>v).Then<DynamicWait>().End(x=>x.Value).Build();
    readonly DurableWorkflowDefinition<int,int> work =
        Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v=>v).Then<Noop>().End(x=>x.Value).Build();

    internal async Task Initialize()
    {
        Log["stage"] = "initialize";
        await using var admin = await Connect(true);
        await Exec(admin, $"create database {database}");
        await using var control = await Connect();
        if (pg) await Exec(control, $"create schema {Schema};create extension pg_stat_statements;");
        Log["server"] = await Scalar(control, pg ? "show server_version" :
            "select convert(varchar(64),serverproperty('ProductVersion'))");
        Log["isolation"] = await Scalar(control, pg ? "show default_transaction_isolation" :
            "select concat('isolation=',transaction_isolation_level,',rcsi=',is_read_committed_snapshot_on,',recovery=',recovery_model_desc) from sys.dm_exec_sessions s cross join sys.databases d where s.session_id=@@spid and d.database_id=db_id()");
        Log["database"] = database;
    }

    internal async Task Verify(Expected[] records)
    {
        await using var services = Provider("verify").BuildServiceProvider();
        await services.GetRequiredService<IWorkflowContractCatalog>().InitializeAsync(token);
        var facts = services.GetRequiredService<IWorkflowEventStore>();
        var bindings = services.GetRequiredService<IWorkflowStartIdempotencyStore>();
        foreach (var item in records)
        {
            var binding = (await bindings.GetStartedAsync(item.Key, token)).Value;
            Require(binding.InstanceId.Value == item.Id && binding.InputFingerprint == item.Fingerprint, "wrong binding");
            var tail = await facts.LoadTailAsync(new(binding.InstanceId), StreamVersion.Empty, token);
            var start = tail.OfType<WorkflowStartedEvent>().Single();
            Require(start.IdempotencyKey == item.Key && start.InputFingerprint == binding.InputFingerprint, "wrong start");
            var terminal = tail.OfType<WorkflowTerminalEvent>().Single();
            Require(terminal.Status == (item.Cancelled ? WorkflowInstanceStatus.Cancelled : WorkflowInstanceStatus.Completed),
                "wrong terminal status");
            Require(tail.OfType<WorkflowWaitRegisteredEvent>().Count() == (item.Cancelled ? 1 : 0), "wrong wait count");
        }
    }

    internal async Task Audit()
    {
        Log["stage"] = "reopen";
        await Verify(expected.ToArray());
        Log["newConnection"] = true;
        Log["stage"] = "restart";
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(Lab).Assembly.Location, "verify" },
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        })!;
        // Only disposable Testcontainers connection strings go to the verifier, via stdin.
        await child.StandardInput.WriteAsync(JsonSerializer.Serialize(new Check(pg, cs, database, expected.ToArray())));
        child.StandardInput.Close();
        var output = child.StandardOutput.ReadToEndAsync(token);
        var errors = child.StandardError.ReadToEndAsync(token);
        await child.WaitForExitAsync(token);
        _ = await errors;
        Require(child.ExitCode == 0 && (await output).Contains("AUDIT OK"), "replacement process did not verify the trial");
        Log["newProcess"] = true;
        Log["verified"] = expected.Count;
        Log["stage"] = "done";
    }

    string Trigger(string name)
    {
        bool authority = name == "authority", wait = name.StartsWith("wait-");
        var table = authority ? "orcacore_instance_authority" : pg ? "orcacore_events" : "orcacore_stream_events";
        var condition = wait ? "event_type='WorkflowWaitRegisteredEvent'" : pg ? "version=1" : "stream_version=1";
        if (pg) return $"""
            create function {Schema}.pause_writer() returns trigger language plpgsql as $$
            begin
                if current_setting('application_name')='writer' {(authority ? "" : "and new."+condition)} then
                    perform pg_advisory_xact_lock(87003501);
                end if;
                return new;
            end $$;
            create trigger pause_writer after insert on {Schema}.{table}
            for each row execute function {Schema}.pause_writer();
            """;
        return $"""
            create trigger [{Schema}].[pause_writer] on [{Schema}].[{table}] after insert as
            begin
                set nocount on;
                if app_name()='writer' and exists(select 1 from inserted {(authority ? "" : "where "+condition)})
                begin
                    declare @r int;
                    exec @r=sys.sp_getapplock @Resource='acquire-test-pause', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=5000;
                    if @r<0 throw 51000,'Test barrier timed out',1;
                end
            end
            """;
    }

    async Task<(int Id, string? Type)> Observe(Task operation, string role, int blocker, DbConnection db, CancellationToken stop)
    {
        string sql = pg ? $"""
            select pid, wait_event_type||'/'||wait_event from pg_stat_activity
            where application_name='{role}' and datname=current_database() and {blocker}=any(pg_blocking_pids(pid))
            """ : $"""
            select convert(int,r.session_id), concat(r.wait_type,'/',left(r.wait_resource,3))
            from sys.dm_exec_requests r join sys.dm_exec_sessions s on r.session_id=s.session_id
            where s.program_name='{role}' and r.blocking_session_id={blocker} and r.wait_type like 'LCK_M_%'
            """;
        await using var query = Cmd(db,sql);
        while (!operation.IsCompleted)
        {
            await using(var reader = await query.ExecuteReaderAsync(stop))
                if (await reader.ReadAsync(stop)) return (reader.GetInt32(0),reader.GetString(1));
            await Task.Delay(8,stop);
        }
        await operation;
        return (0,null);
    }

    internal async Task Pair(string phase)
    {
        bool matching = phase=="matching", conflict=phase=="conflict", same=matching||conflict;
        bool waiting=phase.StartsWith("wait-");
        await using var a = await Worker("writer");
        await using var b = await Worker("peer");
        var chosen = waiting ? waitFlow : flow;
        var ha = a.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(chosen.Reference);
        var hb = b.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(chosen.Reference);
        var catalog = a.GetRequiredService<IWorkflowContractCatalog>();
        var keyA = StartIdempotencyKey.Create("a");
        var keyB = same ? keyA : StartIdempotencyKey.Create("b");
        int input = matching ? 11 : 22;
        if (waiting)
        {
            if (phase=="wait-existing")
            {
                await using var seedHost = await Worker("seeder");
                var hseed = seedHost.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(waitFlow.Reference);
                foreach(int v in new[]{11,22})
                {
                    var seed=(await hseed.StartOrGetAsync(-v,StartIdempotencyKey.Create("seed"+v),token)).GetHandleOrThrow();
                    await Cancel(seedHost,seed);
                }
            }
            foreach (var v in new[]{11,22})
                Require((catalog.Read("event/1/work"+v)!=null)==(phase=="wait-existing"),"wrong initial wait binding");
        }
        await using var gate = await Connect();
        await using var monitor = await Connect();
        await Exec(gate,Trigger(phase));
        var sid = pg ? ((NpgsqlConnection)gate).ProcessID : ((SqlConnection)gate).ServerProcessId;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<Start>? first=null, second=null;
        try
        {
            await using var tx = await gate.BeginTransactionAsync(token);
            await Exec(gate,pg ? "select pg_advisory_xact_lock(87003501)" :
                "declare @r int; exec @r=sys.sp_getapplock @Resource='acquire-test-pause', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=5000; if @r<0 throw 51000,'Gate unavailable',1;", tx);
            stop.CancelAfter(TimeSpan.FromSeconds(4));
            Log["stage"]="barrier";
            var timer=Stopwatch.StartNew();
            first=Task.Run(async()=>await ha.StartOrGetAsync(11,keyA,token),token);
            var paused=await Observe(first,"writer",sid,monitor,stop.Token);
            Require(paused.Type==(pg?"Lock/advisory":"LCK_M_X/APP"),"writer did not enter the required database barrier");
            Log["gateSession"]=sid; Log["writerSession"]=paused.Id; Log["writerWait"]=paused.Type;
            Log["toBarrierMs"]=timer.Elapsed.TotalMilliseconds;
            Log["stage"]="peer";
            timer.Restart();
            second=Task.Run(async()=>await hb.StartOrGetAsync(input,keyB,token),token);
            var peer=await Observe(second,"peer",paused.Id,monitor,stop.Token);
            Log["peerObservedMs"]=timer.Elapsed.TotalMilliseconds;
            Log["peerSession"]=peer.Id; Log["peerWait"]=peer.Type;
            Log["beforeRelease"]=peer.Type is null;
        }
        finally
        {
            await Task.WhenAll(first ?? Task.CompletedTask,second ?? Task.CompletedTask).WaitAsync(token);
        }
        Log["stage"]="verify";
        var owner=(Start.Accepted)await first;
        var other=await second;
        Require(!owner.WasExisting,"first start not new");
        var id=owner.Handle.InstanceId;
        var bindings=b.GetRequiredService<IWorkflowStartIdempotencyStore>();
        var binding=(await bindings.GetStartedAsync("a",token)).Value;
        Require(binding.InstanceId.Equals(id),"first binding mismatch");
        var retry=await hb.StartOrGetAsync(input,keyB,token);
        if (conflict)
        {
            var error=((Start.Conflict)other).Error;
            var again=((Start.Conflict)retry).Error;
            Require(error.Key.Equals(keyA) && error.ExistingInputFingerprint.Value==binding.InputFingerprint &&
                    error.AttemptedInputFingerprint.Equals(again.AttemptedInputFingerprint) &&
                    !error.AttemptedInputFingerprint.Equals(error.ExistingInputFingerprint),"input conflict changed");
        }
        else
        {
            var winner=(Start.Accepted)other;
            var replay=(Start.Accepted)retry;
            Require(winner.WasExisting==same && id.Equals(winner.Handle.InstanceId)==same &&
                    replay.WasExisting && winner.Handle.InstanceId.Equals(replay.Handle.InstanceId),"identity changed");
            if (!same) await Record(winner.Handle,b,"b",22);
        }
        await Record(owner.Handle,a,"a",11);
        Require(((bool)Log["beforeRelease"]!)==!same,"unexpected peer completion order");
        if (waiting)
            foreach(int v in new[]{11,22}) Require(catalog.Read("event/1/work"+v)!=null,"missing wait binding");

        async Task Record(WorkflowInstanceHandle<int> handle,ServiceProvider host,string key,int value)
        {
            if (waiting) await Cancel(host,handle);
            else Require(await handle.GetOutputAsync(token) is WorkflowOutputResult<int>.Available output && output.Output==value,
                "wrong foreground output");
            var row=(await bindings.GetStartedAsync(key,token)).Value;
            expected.Add(new(key,handle.InstanceId.Value,row.InputFingerprint,waiting));
        }
    }

    async Task Cancel(ServiceProvider host,WorkflowInstanceHandle<int> handle)
    {
        Require((await handle.GetSnapshotAsync(token)).ActiveWaits.Count==1,"dynamic wait missing");
        await handle.RequestCancellationAsync(token);
        await host.GetRequiredService<DurableWorkflowRuntime>().DriveAsync(handle.InstanceId,token);
        Require((await handle.GetSnapshotAsync(token)).Status==WorkflowInstanceStatus.Cancelled,"wait cancellation did not finish");
    }

    sealed class DynamicWait : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context,CancellationToken token) =>
            new(new StepResult.WaitForEvent<string>(WorkflowEventContract<string>.Create(EventName.Create("work"+Math.Abs(context.State)),
                EventContractVersion.Initial),CorrelationId.Create("key"+context.State)));
    }
    sealed class Noop : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context,CancellationToken token) => new(new StepResult.Completed());
    }
    sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record,CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
