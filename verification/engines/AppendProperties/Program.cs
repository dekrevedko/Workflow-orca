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
using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var token = budget.Token;
await using var memory = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
var stores = new Dictionary<string, IWorkflowEventStore>
{
    ["InMemory"] = memory.GetRequiredService<IWorkflowEventStore>()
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
    return TraceRunner.Run(args, "workflow append", histories,
        (history, control) => history.CheckAsync(stores, control, token),
        "Negative control replaces a stale expected version with the current version.",
        cases: databases ? 12 : 500);
}
