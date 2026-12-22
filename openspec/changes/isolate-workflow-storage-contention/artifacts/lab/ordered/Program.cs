using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

await using var server = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
await server.StartAsync();
await using var master = new SqlConnection(server.GetConnectionString());
await master.OpenAsync();
await new SqlCommand("create database Turns", master).ExecuteNonQueryAsync();
const int clients = 96;
var all = await Task.WhenAll(Enumerable.Range(1, clients + 1).Select(async n =>
{
    var db = new SqlConnection(new SqlConnectionStringBuilder(server.GetConnectionString())
        { InitialCatalog = "Turns", ApplicationName = "Turns lab " + n, Pooling = false }.ConnectionString);
    await db.OpenAsync();
    return db;
}));
var controller = all[^1];
var observers = all.Take(clients).ToArray();
var variants = new[] { "next_direct" };
for (var round = 0; round < 4; round++)
foreach (var mode in variants.Skip(round).Concat(variants.Take(round)))
{
    var name = $"dbo.{mode}_{round}";
    var cache = mode.EndsWith("_cache", StringComparison.Ordinal) ? "cache 256" : "no cache";
    await using var init = new SqlCommand($"create sequence {name} as bigint start with 1 increment by 1 minvalue 1 no cycle {cache}", controller);
    await init.ExecuteNonQueryAsync();
    var width = new[] {1, 2, 4, 8}[round];
    var issued = new ConcurrentBag<long>();
    var statement = mode.StartsWith("range", StringComparison.Ordinal) ? """
        declare @first sql_variant;
        exec sys.sp_sequence_get_range @sequence_name=@name, @range_size=@size, @range_first_value=@first output;
        select convert(bigint,@first);
        """ : $"select next value for {name} over (order by convert(int, [key])) from openjson(@slots) order by convert(int, [key]);";
    var txs = await Task.WhenAll(observers.Select(async db => (SqlTransaction)await db.BeginTransactionAsync()));
    long start = 0;
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var errors = new ConcurrentBag<int>();
    var work = observers.Select(async (db, i) =>
    {
        await using var cmd = new SqlCommand(statement, db, txs[i]) { CommandTimeout = 5 };
        if (statement.Contains("@name", StringComparison.Ordinal))
        {
            cmd.Parameters.AddWithValue("@name", name);
            cmd.Parameters.AddWithValue("@size", 1L);
        }
        cmd.Parameters.AddWithValue("@slots", JsonSerializer.Serialize(new int[width]));
        await release.Task;
        var begin = Stopwatch.GetTimestamp();
        try
        {
            long value = 0;
            await using var reader = await cmd.ExecuteReaderAsync();
            for(int j=0;j<width;j++)
            {
                if (!await reader.ReadAsync() || reader.GetInt64(0) <= value) throw new Exception("Unordered batch");
                value = reader.GetInt64(0);
                issued.Add(value);
            }
            if (await reader.ReadAsync()) throw new Exception("Extra turns");
            return (value, ms: Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
        }
        catch (SqlException ex) { errors.Add(ex.Number); return (value: 0L, ms: Stopwatch.GetElapsedTime(begin).TotalMilliseconds); }
    }).ToArray();
    var waits = new Dictionary<string, long>();
    var done = Task.WhenAll(work);
    start = Stopwatch.GetTimestamp();
    release.SetResult();
    while (!done.IsCompleted)
    {
        await using var cmd = new SqlCommand("""
            select r.wait_type,count_big(*) from sys.dm_exec_requests r join sys.dm_exec_sessions s on s.session_id=r.session_id
            where s.program_name like 'Turns lab %' and r.session_id<>@@spid and r.wait_type is not null group by r.wait_type
            """, controller);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) waits[reader.GetString(0)] = waits.GetValueOrDefault(reader.GetString(0)) + reader.GetInt64(1);
        await Task.Delay(10);
    }
    var total = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    var rows = await done;
    await Task.WhenAll(txs.Select(t => t.RollbackAsync()));
    foreach (var tx in txs) await tx.DisposeAsync();
    var times = rows.Where(r => r.value != 0).Select(r => r.ms).Order().ToArray();
    var values = rows.Where(r => r.value != 0).Select(r => r.value).Order().ToArray();
    var next = (long)(await new SqlCommand($"select next value for {name}", controller).ExecuteScalarAsync())!;
    if (values.Distinct().Count() != values.Length || values.Any(v => v >= next) || errors.IsEmpty && (next != clients * width + 1 || issued.Distinct().Count() != clients * width))
        throw new InvalidOperationException("Sequence reused an allocation or returned an unexpected high water mark.");
    double? Rank(double p) => times.Length == 0 ? null : times[(int)Math.Ceiling(p * times.Length) - 1];
    Console.WriteLine("TURNS " + JsonSerializer.Serialize(new { round,mode,width,clients,completed=values.Length,
        failures=errors.GroupBy(v=>v).ToDictionary(g=>g.Key,g=>g.Count()),next,total,p50=Rank(.5),p95=Rank(.95),p99=Rank(.99),waits }));
}
foreach (var db in all) await db.DisposeAsync();
