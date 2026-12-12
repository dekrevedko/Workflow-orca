using Docker.DotNet.Models;
using Microsoft.Data.SqlClient;
using DotNet.Testcontainers.Configurations;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Testcontainers.MsSql;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
public sealed class SqlServerDagDatabaseCrashTests
{
    [Fact]
    public async Task CommittedDagDataSurvivesDatabaseKill()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .WithPassword("OrcaCore!123").Build();
        await container.StartAsync(token);
        const string schema = "orcacore_crash";
        var documents = new SqlServerStateDocumentStore(container.GetConnectionString(), schema);
        await documents.InitializeAsync(token);
        var first = new SqlServerWorkflowStore(documents, TimeProvider.System);
        await DagRunCertification.DatabaseCrashRecoveryAsync(first, async ct =>
        {
            using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.NewGuid()).Build();
            await docker.Containers.KillContainerAsync(container.Id, new ContainerKillParameters { Signal = "KILL" }, ct);
            await docker.Containers.StartContainerAsync(container.Id, new ContainerStartParameters(), ct);
            var inspection = await docker.Containers.InspectContainerAsync(container.Id, ct);
            var builder = new SqlConnectionStringBuilder(container.GetConnectionString());
            builder.DataSource = $"{container.Hostname},{inspection.NetworkSettings!.Ports!["1433/tcp"]![0].HostPort}";
            var connectionString = builder.ConnectionString;
            for (var attempt = 0; ; attempt++)
            {
                try { await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(ct); break; }
                catch (SqlException) when (attempt < 60 && !ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, ct);
                }
            }
            var reopened = new SqlServerStateDocumentStore(connectionString, schema);
            await reopened.InitializeAsync(ct);
            return new SqlServerWorkflowStore(reopened, TimeProvider.System);
        }, token);
    }
}
