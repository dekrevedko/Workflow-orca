using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace CommitRecovery;

internal static class Database
{
    internal static ServiceProvider Open(string provider, string connection)
    {
        var services = new ServiceCollection().AddSingleton(TimeProvider.System);
        if (provider == "postgres")
            services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
        else if (provider == "sqlserver")
            services.AddOrcaCoreSqlServerDurableProvider(new(connection, "commit_recovery"));
        else throw new ArgumentException("Unknown provider");
        return services.BuildServiceProvider();
    }

    internal static async Task RunAsync(string provider, Evidence evidence, CancellationToken token, string? focus)
    {
        var postgres = provider == "postgres";
        await using IContainer database = postgres
            ? new PostgreSqlBuilder("postgres:17-alpine").WithDatabase("commit_recovery")
                .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on").Build()
            : new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await database.StartAsync(token);
        if (database is MsSqlContainer sql)
        {
            await using var master = new SqlConnection(sql.GetConnectionString());
            await master.OpenAsync(token);
            await using var command = new SqlCommand("CREATE DATABASE commit_recovery", master);
            await command.ExecuteNonQueryAsync(token);
        }

        using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.NewGuid()).Build();
        async Task<string> ConnectAsync()
        {
            var inspection = await docker.Containers.InspectContainerAsync(database.Id, token);
            string port = inspection.NetworkSettings!.Ports![postgres ? "5432/tcp" : "1433/tcp"]![0].HostPort!;
            var connection = database is PostgreSqlContainer pg
                ? new NpgsqlConnectionStringBuilder(pg.GetConnectionString()) { Port = int.Parse(port), Pooling = false }.ConnectionString
                : new SqlConnectionStringBuilder(((MsSqlContainer)database).GetConnectionString())
                {
                    InitialCatalog = "commit_recovery", DataSource = $"{database.Hostname},{port}",
                    Pooling = false, ConnectRetryCount = 0, ConnectTimeout = 5
                }.ConnectionString;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (postgres)
                    {
                        await using var db = new NpgsqlConnection(connection);
                        await db.OpenAsync(token);
                        await using var query = new NpgsqlCommand(
                            "SELECT current_setting('fsync') = 'on' AND current_setting('synchronous_commit') = 'on'", db);
                        if (await query.ExecuteScalarAsync(token) is not true) throw new InvalidDataException("PostgreSQL durability disabled");
                    }
                    else
                    {
                        await using var db = new SqlConnection(connection);
                        await db.OpenAsync(token);
                        await using var query = new SqlCommand("SELECT CAST(delayed_durability AS int) FROM sys.databases WHERE name = DB_NAME()", db);
                        if (await query.ExecuteScalarAsync(token) is not 0) throw new InvalidDataException("SQL Server delayed durability enabled");
                    }
                    return connection;
                }
                catch (System.Data.Common.DbException) when (attempt < 60 && !token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, token);
                }
            }
        }

        string connection = await ConnectAsync();
        await using (var a = Open(provider, connection))
        await using (var b = Open(provider, connection))
        {
            foreach (var setup in a.GetServices<IHostedService>()) await setup.StartAsync(token);
            if (focus != "--delivery") await Takeover.RunAsync(a, b, token, provider, connection);
            if (focus == "--takeover") return;
        }
        // Reopen with unmodified provider clocks for the separate stream races.
        if (focus == null)
        {
            await using var a = Open(provider, connection);
            await using var b = Open(provider, connection);
            await Race.AllAsync(a.GetRequiredService<IWorkflowEventStore>(), b.GetRequiredService<IWorkflowEventStore>(), evidence, token);
        }

        foreach (bool committed in new[] { false, true })
        {
            var delivery = new Delivery(Guid.NewGuid());
            await using (var writer = Open(provider, connection))
            {
                await delivery.PrepareAsync(writer, evidence, token);
                if (!committed) await StagedWrite.InstallAsync(postgres, connection, token, delivery: true);
                var pending = delivery.CommitAsync(writer, token);
                if (committed) await pending;
                else await StagedWrite.WaitAsync(postgres, connection, token);
                await docker.Containers.KillContainerAsync(database.Id, new ContainerKillParameters { Signal = "KILL" }, token);
                if (!committed)
                {
                    try
                    {
                        await pending.WaitAsync(TimeSpan.FromSeconds(20), token);
                        throw new InvalidDataException("Interrupted transaction returned success");
                    }
                    catch (Exception ex) when (ex is System.Data.Common.DbException or IOException ||
                        ex.InnerException is System.Data.Common.DbException) { }
                }
            }
            if (!await docker.Containers.StartContainerAsync(database.Id, new ContainerStartParameters(), token))
                throw new InvalidDataException("Database did not restart");
            connection = await ConnectAsync();
            if (!committed) await StagedWrite.RemoveAsync(postgres, connection, token, delivery: true);
            await using var reader = Open(provider, connection);
            await delivery.RecoverAsync(reader, evidence, committed, token);
        }
        if (focus == "--delivery") return;

        foreach (int target in Enumerable.Range(1, 7))
        foreach (var phase in Enum.GetValues<Boundary>())
        {
            bool after = phase == Boundary.After;
            bool terminal = target == 7 && after;
            string? digest = null;
            async Task KillDatabase() =>
                await docker.Containers.KillContainerAsync(database.Id, new ContainerKillParameters { Signal = "KILL" }, token);
            var cut = await Crash.StopWorkerAsync(new(provider, connection, target, phase), async (point, input) =>
            {
                await using var prior = Open(provider, connection);
                digest = await evidence.CheckAsync(prior.GetRequiredService<IWorkflowEventStore>(), point.Id, point.Writes, terminal);
                if (phase != Boundary.Staged) return;
                await StagedWrite.InstallAsync(postgres, connection, token);
                await input.WriteLineAsync("append");
                await StagedWrite.WaitAsync(postgres, connection, token);
                await KillDatabase();
            }, token);
            if (phase != Boundary.Staged) await KillDatabase();
            if (!await docker.Containers.StartContainerAsync(database.Id, new ContainerStartParameters(), token))
                throw new InvalidDataException("Database did not restart");
            connection = await ConnectAsync();
            if (phase == Boundary.Staged) await StagedWrite.RemoveAsync(postgres, connection, token);
            await using var next = Open(provider, connection);
            var store = next.GetRequiredService<IWorkflowEventStore>();
            if (digest != await evidence.CheckAsync(store, cut.Id, cut.Writes, terminal))
                throw new InvalidDataException("Checkpoint or journal changed across database restart");
            using var worker = new Worker(store) { Writes = cut.Writes };
            await worker.DriveAsync(cut.Id, token);
            await evidence.FinishAsync(worker, store, cut.Id, cut.Writes, cut.Attempts.Concat(worker.Attempts),
                !after && target % 2 == 0 ? target / 2 : 0);
            Console.WriteLine($"{provider}: recovered {phase} at expected version {target}, journal and checkpoint matched.");
        }
    }
}
