// Disposable provider probe. Do pool inspections cause writes? Can one pool block another?
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Data.SqlClient;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using DotNet.Testcontainers.Containers;
foreach(bool postgres in args[0]=="read"?new[]{false}:new[]{false,true})
{
    await using IDatabaseContainer db= postgres ? new PostgreSqlBuilder("postgres:17-alpine").Build() :
        new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    await db.StartAsync();
    using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var t=cts.Token;
    var cs=db.GetConnectionString();
    var builder=Host.CreateEmptyApplicationBuilder(null);
    if(postgres)
    {
        await using var c=new NpgsqlConnection(cs);
        await c.OpenAsync(t);
        await using var command=new NpgsqlCommand("create schema lab",c);
        await command.ExecuteNonQueryAsync(t);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(cs,"lab"));
    }
    else builder.Services.AddOrcaCoreSqlServerDurableProvider(new(cs,"lab"));
    using var host=builder.Build();
    await host.StartAsync(t);
    var pool=host.Services.GetRequiredService<IResourcePoolStore>();
    foreach(var key in new[]{"a","b"})await pool.UpsertPoolAsync(new(key,1,TimeSpan.FromMinutes(3)),t);
    var now=DateTimeOffset.UtcNow;
    async Task Acquire()
    {
        var result=await pool.AcquireAsync(new(InstanceId.Parse("00000000-0000-0000-0000-000000000001"),
            "test",[new("b",1)],now,now.AddMinutes(3)),t);
        if(result.Tickets.Count!=1)throw new InvalidOperationException("Failed to acquire B");
    }
    if(!postgres)
    {
        await using var sql=new SqlConnection(cs);
        await sql.OpenAsync(t);
        async Task<long> Version()
        {
            await using var query=new SqlCommand("select state_revision from lab.orcacore_provider_state where state_key=N'resource-pools'",sql);
            return (long)(await query.ExecuteScalarAsync(t))!;
        }
        var start=await Version();
        for(int i=0;i<10;i++)
        {
            if((await pool.GetPoolAsync("a",t)).Value.AvailableCapacity!=1)throw new InvalidOperationException();
            if((await pool.ListPoolsAsync(t)).Count!=2)throw new InvalidOperationException();
        }
        var after=await Version();
        await Acquire();
        var committed=await Version();
        Console.WriteLine($"SQL revisions before={start} after20={after} afterAcquire={committed}");
        if(after-start!=(args[0]=="read"?0:20)||committed-after!=1)throw new InvalidOperationException("Revision mismatch");
    }
    else
    {
        await using var pg=new NpgsqlConnection(cs);
        await pg.OpenAsync(t);
        await using var tx=await pg.BeginTransactionAsync(t);
        await using var pin=new NpgsqlCommand("select pool_name from lab.orcacore_resource_pools where pool_name='a' for update",pg,tx);
        if((string?)await pin.ExecuteScalarAsync(t)!="a")throw new InvalidOperationException("Missing A");
        var attempt=Acquire();
        await using var observe=new NpgsqlCommand("""
            select l.mode from pg_locks l where not l.granted and l.relation='lab.orcacore_resource_pools'::regclass
              and pg_backend_pid()=any(pg_blocking_pids(l.pid))
            """,pg,tx);
        string? wait=null;
        for(int i=0; i<100 && !attempt.IsCompleted; i++){
            wait=(string?)await observe.ExecuteScalarAsync(t);
            if(wait!=null)break;
            await Task.Delay(20,t);
        }
        Console.WriteLine($"PG holding=A request=B wait={wait} completedBeforeRelease={attempt.IsCompleted}");
        await tx.RollbackAsync(t);
        await attempt;
        if(wait!="ExclusiveLock")throw new InvalidOperationException("No observed exclusion");
    }
    if((await pool.GetPoolAsync("b",t)).Value.AvailableCapacity!=0||
        (await pool.GetPoolAsync("a",t)).Value.AvailableCapacity!=1)throw new InvalidOperationException("Wrong pool state");
    await host.StopAsync(t);
    Console.WriteLine("POOL VERIFIED "+(postgres?"PG":"SQL"));
}
