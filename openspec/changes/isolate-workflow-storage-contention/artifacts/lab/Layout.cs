// Disposable SQL Server lab. Where does blocking move if we isolate initialization or state?
// Only connects to a newly created Testcontainers instance. No product or user databases.
using Microsoft.Data.SqlClient;
using System.Data;
using System.Diagnostics;
using System.Text.Json;
using Testcontainers.MsSql;

await using var db = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
await db.StartAsync();
var cs = db.GetConnectionString();
async Task<SqlConnection> Open()
{
    var c = new SqlConnection(cs);
    await c.OpenAsync();
    return c;
}
SqlCommand Cmd(SqlConnection c, SqlTransaction? tx, string sql, params (string,object)[] data)
{
    var cmd=new SqlCommand(sql,c,tx) { CommandTimeout=10 };
    foreach(var (k,v) in data)
        if(v is string s)cmd.Parameters.Add(k,SqlDbType.NVarChar,-1).Value=s;
        else cmd.Parameters.AddWithValue(k,v);
    return cmd;
}
async Task Exec(SqlConnection c, SqlTransaction? tx, string sql, params (string,object)[] data)
{
    await using var cmd=Cmd(c,tx,sql,data);
    await cmd.ExecuteNonQueryAsync();
}
async Task<object> Scalar(SqlConnection c, SqlTransaction? tx, string sql, params (string,object)[] data)
{
    await using var cmd=Cmd(c,tx,sql,data);
    return (await cmd.ExecuteScalarAsync())!;
}
await using var admin=await Open();
await Exec(admin,null,"""
create table auth (instance_id uniqueidentifier not null primary key, recover_at datetimeoffset(7) null, payload nvarchar(max) null);
create index ix_rec on auth(recover_at, instance_id) where recover_at is not null;
create table doc (id int not null primary key, body nvarchar(max) not null);
create table head (id int not null primary key, epoch int not null, v int not null);
create table fact (id int not null, v int not null, body nvarchar(max) not null, primary key(id,v));
create table work (id int not null, v int not null, primary key(id,v));
""");
const string fence="""
declare @r int;
exec @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
if @r<0 throw 51000,'Failed application lock',1;
""";
Console.WriteLine("SERVER "+await Scalar(admin,null,"select cast(serverproperty('ProductVersion') as varchar(60))"));
async Task Hold(bool keyed, bool split, bool same)
{
    await Exec(admin,null,"truncate table auth");
    await using var blocker=await Open();
    await using var a=await Open();
    await using var b=await Open();
    await using var t0=blocker.BeginTransaction(IsolationLevel.Serializable);
    await using var t1=a.BeginTransaction(IsolationLevel.Serializable);
    await using var t2=b.BeginTransaction(IsolationLevel.Serializable);
    await Exec(blocker,t0,fence,("@key","workflow"));
    var id=Guid.NewGuid();
    async Task Enter(SqlConnection c, SqlTransaction tx, Guid k,string doc)
    {
        if(keyed)await Exec(c,tx,fence,("@key","init:"+k));
        var hints=keyed?"readcommittedlock":"updlock,holdlock";
        await Exec(c,tx,$"""
            if not exists (select 1 from auth with ({hints}) where instance_id=@i)
                insert into auth(instance_id) values(@i);
            select payload from auth with(updlock,holdlock) where instance_id=@i;
            """,("@i",k));
        await Exec(c,tx,fence,("@key",doc));
    }
    async Task<string> Observe(SqlConnection c,Task work)
    {
        var sw=Stopwatch.StartNew();
        while(!work.IsCompleted && sw.ElapsedMilliseconds<2500)
        {
            var s=(string?)await Scalar(admin,null,"""
                select concat(blocking_session_id,'/',wait_type,'/',left(wait_resource,3))
                from sys.dm_exec_requests where session_id=@id and blocking_session_id>0
                """,("@id",c.ServerProcessId));
            if(s is not null)return s;
            await Task.Delay(10);
        }
        await work.WaitAsync(TimeSpan.FromMilliseconds(100));
        return "proceeded";
    }
    var first=Enter(a,t1,id,"workflow");
    var w1=await Observe(a,first);
    var second=Enter(b,t2,same?id:Guid.NewGuid(),split&&!same?"other":"workflow");
    var w2=await Observe(b,second);
    Console.WriteLine($"HOLD keyed={keyed} split={split} same={same} blocker={blocker.ServerProcessId} A={a.ServerProcessId} waits={w1} B={b.ServerProcessId} waits={w2}");
    if(!w1.StartsWith(blocker.ServerProcessId+"/",StringComparison.Ordinal))throw new Exception("A did not reach blocker");
    if(same && !w2.StartsWith(a.ServerProcessId+"/",StringComparison.Ordinal))throw new Exception("Missed same-ID exclusion");
    await t0.RollbackAsync();
    await first;
    await t1.CommitAsync();
    await second;
    await t2.CommitAsync();
    if((int)await Scalar(admin,null,"select count(*) from auth")!=(same?1:2))throw new Exception("Unexpected authority result");
}
bool deep=args.FirstOrDefault()=="history";
if(!deep)for(int i=0;i<3;i++)
{
    foreach(bool keyed in new[]{false,true})
    {
        await Hold(keyed,false,false);
        await Hold(keyed,true,false);
        await Hold(keyed,true,true);
    }
}

// A reduced commit with the same business intent in every layout. Payloads include
// a 512-character base record, per-step immutable fact and outbox identity.
const int active=24, rounds=4;
string Body(int id,int v)=>$"{id:D5}/{v}/"+new string((char)('a'+v%24),512);
async Task Trial(string mode,int idle,int repetition,int prior=0)
{
    int count=active+idle;
    await Exec(admin,null,"truncate table head; truncate table doc; truncate table fact; truncate table work");
    var initial=Enumerable.Range(0,count).Select(i=>new StreamRow(i,1,prior,Enumerable.Range(0,prior+1).Select(v=>Body(i,v)).ToList(),Enumerable.Range(1,prior).ToList())).ToArray();
    if(mode=="all")
        await Exec(admin,null,"insert into doc values(0,@body)",("@body",JsonSerializer.Serialize(initial)));
    else if(mode=="one")
        await Exec(admin,null,"insert into doc select cast([key] as int),value from openjson(@rows)",
            ("@rows",JsonSerializer.Serialize(initial.Select(row=>new[]{row}))));
    else await Exec(admin,null,"""
        insert into head select cast([key] as int),1,@prior from openjson(@rows);
        insert into fact select cast(a.[key] as int),cast(b.[key] as int),b.value
            from openjson(@rows) a cross apply openjson(a.value) b;
        insert into work select id,v from fact where v>0;
        """,("@rows",JsonSerializer.Serialize(initial.Select(row=>row.Events))),("@prior",prior));
    long written=0,read=0;
    async Task<bool> Commit(int id,int expected,int epoch,bool abort=false)
    {
        await using var c=await Open();
        await using var t=c.BeginTransaction(IsolationLevel.ReadCommitted);
        var payload=Body(id,expected+1);
        if(mode=="rows")
        {
            var ok=(int)await Scalar(c,t,"""
                update head set v=v+1 where id=@id and epoch=@epoch and v=@v;
                if @@rowcount=0 begin select 0; return; end;
                insert into fact values(@id,@v+1,@body);
                insert into work values(@id,@v+1);
                select 1;
                """,("@id",id),("@epoch",epoch),("@v",expected),("@body",payload));
            if(ok==0){await t.RollbackAsync();return false;}
            Interlocked.Add(ref written,payload.Length);
        }
        else
        {
            var k=mode=="all"?0:id;
            var input=(string)await Scalar(c,t,"select body from doc with(updlock,holdlock) where id=@k",("@k",k));
            Interlocked.Add(ref read,input.Length);
            var all=JsonSerializer.Deserialize<StreamRow[]>(input)!;
            int idx=mode=="all"?id:0;
            var row=all[idx];
            if(row.Id!=id||row.Version!=expected||row.Epoch!=epoch){await t.RollbackAsync();return false;}
            row.Events.Add(payload);
            row.Work.Add(expected+1);
            all[idx]=row with {Version=expected+1};
            var json=JsonSerializer.Serialize(all);
            await Exec(c,t,"update doc set body=@p where id=@k",("@p",json),("@k",k));
            Interlocked.Add(ref written,json.Length);
        }
        if(abort){await t.RollbackAsync();return false;}
        await t.CommitAsync();
        return true;
    }
    async Task Check(bool raced)
    {
        if(mode=="rows")
        {
            foreach(var table in new[]{"head","fact","work"})
            {
                var map=new HashSet<(int,int)>();
                for(int i=0;i<count;i++)
                {
                    int v=i<active?prior+rounds+(raced&&i==0?1:0):prior;
                    for(int j=table=="head"?v:table=="work"?1:0;j<=v;j++)map.Add((i,j));
                }
                await using var cmd=Cmd(admin,null,$"select id,v{(table=="fact"?",body":table=="head"?",epoch":"")} from {table}");
                await using var rows=await cmd.ExecuteReaderAsync();
                while(await rows.ReadAsync())
                {
                    var id=rows.GetInt32(0);var v=rows.GetInt32(1);
                    if(!map.Remove((id,v)) || (table=="fact" && rows.GetString(2)!=Body(id,v)) ||
                        (table=="head" && rows.GetInt32(2)!=1))throw new Exception("Bad row");
                }
                if(map.Count!=0)throw new Exception("Missing rows");
            }
        }
        else
        {
            var seen=new HashSet<int>();
            await using var cmd=Cmd(admin,null,"select body from doc");
            await using var rows=await cmd.ExecuteReaderAsync();
            while(await rows.ReadAsync())
                foreach(var row in JsonSerializer.Deserialize<StreamRow[]>(rows.GetString(0))!)
                {
                    int v=row.Id<active?prior+rounds+(raced&&row.Id==0?1:0):prior;
                    if(!seen.Add(row.Id)||row.Id<0||row.Id>=count||row.Epoch!=1||row.Version!=v||
                       !row.Events.SequenceEqual(Enumerable.Range(0,v+1).Select(j=>Body(row.Id,j)))||
                       !row.Work.SequenceEqual(Enumerable.Range(1,v))) throw new Exception("Bad document");
                }
            if(seen.Count!=count)throw new Exception("Missing documents");
        }
    }
    var times=new double[active*rounds];
    var elapsed=Stopwatch.StartNew();
    for(int r=0;r<rounds;r++)
        await Task.WhenAll(Enumerable.Range(0,active).Select(async id=>{
            var timer=Stopwatch.StartNew();
            if(!await Commit(id,prior+r,1))throw new Exception("Rejected fresh commit");
            times[r*active+id]=timer.Elapsed.TotalMilliseconds;
        }));
    elapsed.Stop();
    long measured=written, measuredRead=read;
    await Check(false);
    if(await Commit(0,prior+rounds,0)||await Commit(0,prior+rounds-1,1)||await Commit(0,prior+rounds,1,true))
        throw new Exception("Stale or aborted write accepted");
    await Check(false);
    var race=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Commit(0,prior+rounds,1)));
    if(race.Count(x=>x)!=1)throw new Exception("Race");
    await Check(true);
    Console.WriteLine("LAYOUT "+JsonSerializer.Serialize(new { mode,idle,prior,repetition,active,rounds,ms=elapsed.Elapsed.TotalMilliseconds,
        p95=times.Order().ElementAt((int)Math.Ceiling(.95*times.Length)-1),inputChars=measuredRead,outputChars=measured,verified=true }));
}
if(deep)
{
    for(int r=-1;r<5;r++)
        foreach(int n in (r==-1?new[]{0}:new[]{0,64,256}))
            for(int j=0;j<2;j++)await Trial((j+r)%2==0?"one":"rows",0,r,n);
}
else
{
string[] modes=["all","one","rows"];
for(int r=-1;r<3;r++)
    foreach(int n in (r==-1?new[]{0}:new[]{0,256,1024}))
        for(int j=0;j<3;j++)await Trial(modes[(j+3+r)%3],n,r);
}
Console.WriteLine("LAB VERIFIED");
sealed record StreamRow(int Id, int Epoch,int Version,List<string> Events,List<int> Work);
