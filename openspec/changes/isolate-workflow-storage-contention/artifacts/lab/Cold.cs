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
// Testcontainers only. Run as the Layout program in the exported lab.
await using var a = await Open();
await using var b = await Open();
await Exec(admin, null, "create table cold (id uniqueidentifier primary key, owner int not null)");
foreach (var mode in new[] { "range", "key", "unique" })
foreach (var same in new[] { false, true })
for (var trial = 0; trial < 3; trial++)
{
    await Exec(admin, null, "truncate table cold");
    var first = Guid.NewGuid();
    var other = same ? first : Guid.NewGuid();
    var statement = mode switch
    {
        "range" => "if not exists(select 1 from cold with(updlock,holdlock) where id=@id) insert cold values(@id,@owner);",
        "key" => """
            declare @r int, @k nvarchar(255)=concat(object_id('cold'),':',convert(nvarchar(36),@id));
            exec @r=sys.sp_getapplock @Resource=@k,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
            if @r<0 throw 51000,'Reservation failed',1;
            if not exists(select 1 from cold with(readcommittedlock) where id=@id) insert cold values(@id,@owner);
            """,
        _ => "insert cold values(@id,@owner);"
    };
    statement += " select owner from cold with(updlock,holdlock) where id=@id;";
    using var one = a.BeginTransaction(IsolationLevel.Serializable);
    using var two = b.BeginTransaction(IsolationLevel.Serializable);
    await Scalar(a, one, statement, ("@id",first), ("@owner",1));
    var timer = Stopwatch.StartNew();
    var pending = Scalar(b, two, statement, ("@id",other), ("@owner",2));
    var wait = "";
    while (!pending.IsCompleted && timer.ElapsedMilliseconds < 2000)
    {
        var result = await Scalar(admin,null,"select wait_type from sys.dm_exec_requests where session_id=@b and blocking_session_id=@a",("@a",a.ServerProcessId),("@b",b.ServerProcessId));
        if(result is string s) { wait=s; break; }
        await Task.Delay(10);
    }
    var early = pending.IsCompleted;
    one.Commit();
    int owner;
    var conflict = 0;
    try { owner = (int)await pending; two.Commit(); }
    catch(SqlException error) when (error.Number is 2627 or 2601)
    {
        two.Rollback();
        conflict = error.Number;
        owner = (int)await Scalar(b,null,"select owner from cold where id=@id",("@id",other));
    }
    if(owner != (same?1:2)) throw new InvalidOperationException();
    Console.WriteLine(JsonSerializer.Serialize(new { mode,same,trial,early,wait,owner,conflict }));
}
