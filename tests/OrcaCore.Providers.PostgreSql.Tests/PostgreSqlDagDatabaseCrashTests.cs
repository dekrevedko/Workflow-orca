using Docker.DotNet.Models;
using Npgsql;
using DotNet.Testcontainers.Configurations;
using OrcaCore.ProviderCertification;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlDagDatabaseCrashTests
{
    [Fact]
    public async Task CommittedDagDataSurvivesDatabaseKill()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("orcacore").WithUsername("orcacore").WithPassword("orcacore")
            .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on").Build();
        await container.StartAsync(token);
        await using var first = new PostgreSqlWorkflowStore(container.GetConnectionString(), TimeProvider.System);
        await first.InitializeAsync(token);
        PostgreSqlWorkflowStore? reopened = null;
        try
        {
            await DagRunCertification.DatabaseCrashRecoveryAsync(first, async ct =>
            {
                // The standard test image options favor speed over durability. Verify both
                // effective settings before using this instance as crash evidence.
                await using (var connection = new NpgsqlConnection(container.GetConnectionString()))
                {
                    await connection.OpenAsync(ct);
                    await using var command = new NpgsqlCommand(
                        "SELECT current_setting('fsync'), current_setting('synchronous_commit')", connection);
                    await using var reader = await command.ExecuteReaderAsync(ct);
                    Assert.True(await reader.ReadAsync(ct));
                    Assert.Equal("on", reader.GetString(0));
                    Assert.Equal("on", reader.GetString(1));
                }
                using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.NewGuid()).Build();
                await docker.Containers.KillContainerAsync(container.Id, new ContainerKillParameters { Signal = "KILL" }, ct);
                await docker.Containers.StartContainerAsync(container.Id, new ContainerStartParameters(), ct);
                var inspection = await docker.Containers.InspectContainerAsync(container.Id, ct);
                var connectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
                { Port = int.Parse(inspection.NetworkSettings!.Ports!["5432/tcp"]![0].HostPort) }.ConnectionString;
                for (var attempt = 0; ; attempt++)
                {
                    try { await using var connection = new NpgsqlConnection(connectionString); await connection.OpenAsync(ct); break; }
                    catch (NpgsqlException) when (attempt < 60 && !ct.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, ct);
                    }
                }
                reopened = new PostgreSqlWorkflowStore(connectionString, TimeProvider.System);
                await reopened.InitializeAsync(ct);
                return reopened;
            }, token);
        }
        finally { if (reopened is not null) await reopened.DisposeAsync(); }
    }
}
