using FsCheck.Fluent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.Verification;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

var databases = args is ["--databases", ..];
if (databases) args = args[1..];
var competition = args is ["--competition", ..];
if (competition) args = args[1..];
using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var token = budget.Token;
await using var memory = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
var stores = new Dictionary<string, IWorkflowEventStore>
{
    ["InMemory"] = memory.GetRequiredService<IWorkflowEventStore>()
};
var providers = new Dictionary<string, ServiceProvider>
{
    ["InMemory"] = memory
};
if (!databases) return Run();

await using var pg = new PostgreSqlBuilder("postgres:17-alpine").Build();
await using var sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
await Task.WhenAll(pg.StartAsync(token), sql.StartAsync(token));
await using var postgres = new ServiceCollection()
    .AddOrcaCorePostgreSqlDurableProvider(new(pg.GetConnectionString(), "public"))
    .BuildServiceProvider();
await using var sqlServer = new ServiceCollection()
    .AddOrcaCoreSqlServerDurableProvider(new(sql.GetConnectionString(), "orca_append"))
    .BuildServiceProvider();
foreach (var (name, services) in new[] { ("PostgreSQL", postgres), ("SQL Server", sqlServer) })
{
    await services.GetRequiredService<IHostedService>().StartAsync(token);
    providers.Add(name, services);
    stores.Add(name, services.GetRequiredService<IWorkflowEventStore>());
}
return Run();

int Run()
{
    var histories = Arb.From(
        from first in Gen.Elements(Op.Single, Op.Pair)
        from tail in Gen.Elements(Enum.GetValues<Op>()).ArrayOf(8)
        select new History([first, Op.ReplayLast, Op.Stale, Op.Pair, Op.ReplayFirst, .. tail]),
        history => history.Steps.Select((_, i) =>
            new History([.. history.Steps[..i], .. history.Steps[(i + 1)..]])));
    Console.WriteLine($"Providers: {string.Join(", ", stores.Keys)}");
    if (args is ["--differential", ..]) return Differential.Run(args[1..], providers, token);
    if (competition)
    {
        var leases = Arb.From(Gen.Choose(1, 60), seconds => seconds > 1 ? [1] : Array.Empty<int>());
        return TraceRunner.Run(args, "competing continuations", leases, async (seconds, control) =>
        {
            foreach (var release in new[] { false, true })
            {
                var identity = Guid.NewGuid();
                foreach (var (name, store) in stores)
                {
                    try
                    {
                        await ContinuationRace.RunAsync(store, providers[name].GetRequiredService<IWorkflowOutboxStore>(),
                            providers[name].GetRequiredService<ITimerScheduler>(), seconds, release, identity, token, control);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return $"{name} release={release}: {ex}";
                    }
                }
            }
            return null;
        }, "Negative control uses the current attempt to dispatch prematurely.",
            cases: databases ? 6 : 100);
    }
    return TraceRunner.Run(args, "workflow append", histories,
        (history, control) => history.CheckAsync(stores, control, token),
        "Negative control replaces a stale expected version with the current version.",
        cases: databases ? 12 : 500);
}
