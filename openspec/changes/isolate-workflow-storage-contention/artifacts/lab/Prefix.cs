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
await using var a = await Open();
await using var b = await Open();
await Exec(admin, null, """
    create table queue (row_id int primary key, stream_id int not null, status int not null, worker_turn int not null, payload nvarchar(max) not null);
    create index ix_active on queue(status,stream_id,worker_turn,row_id);
    insert queue values (1,1,0,1,N'first'),(2,1,0,2,N'sibling'),(3,2,0,3,N'next');
    """);
foreach (var held in new[]{ "updlock","xlock" })
foreach (var locked in new[]{ 1, 2 })
{
    using var one = a.BeginTransaction();
    await Scalar(a,one,$"select payload from queue with(rowlock,{held}) where row_id=@id",("@id",locked));
    var timer = Stopwatch.StartNew();
    using var two = b.BeginTransaction();
    var picked = await Scalar(b,two,"""
        set lock_timeout 1000;
        declare @ids table(id int primary key, owner int, turn int);
        insert @ids select row_id,stream_id,worker_turn from queue with(index(ix_active),readcommittedlock)
            where status in(0,2,3);
        declare @ready table(id int primary key, owner int, turn int, body nvarchar(max));
        insert @ready
            select q.row_id,i.owner,i.turn,q.payload from @ids i
            join queue q with(forceseek,updlock,readpast,readcommittedlock) on q.row_id=i.id
            option (loop join,force order);
        select top 1 id from @ready r where not exists (
            select 1 from @ids i where i.owner=r.owner and not exists(select 1 from @ready x where x.id=i.id))
            order by turn;
        """);
    Console.WriteLine(JsonSerializer.Serialize(new {held,locked,picked,elapsedMs=timer.ElapsedMilliseconds}));
    if ((int)picked != 3) throw new InvalidOperationException();
    two.Commit();
    one.Commit();
}
