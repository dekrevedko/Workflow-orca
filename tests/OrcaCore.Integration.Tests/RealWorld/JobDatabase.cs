using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore.Examples;
using OrcaCore.Hosting;
using OrcaCore.Examples.PostgreSql;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.RealWorld;

// Each test class owns a PostgreSQL container. Only these fixtures supply SQL and connection strings.
public sealed class JobDatabase : IAsyncLifetime
{
    private readonly PostgreSqlContainer database = new PostgreSqlBuilder("postgres:17-alpine").Build();
    internal string ConnectionString => database.GetConnectionString();
    internal NpgsqlDataSource Data { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        await database.StartAsync(token);
        Data = NpgsqlDataSource.Create(database.GetConnectionString());
        await using var setup = Data.CreateCommand("""
            CREATE TABLE job_receipt (
                batch text NOT NULL, slice integer NOT NULL, operation text NOT NULL,
                PRIMARY KEY (batch, slice)
            )
            """);
        await setup.ExecuteNonQueryAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        if (Data is not null) await Data.DisposeAsync();
        await database.DisposeAsync();
    }

    internal HostApplicationBuilder Builder()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(
            new PostgreSqlDurableProviderOptions(database.GetConnectionString(), "public"));
        return builder;
    }

    internal IHost Worker(JobStore? execution = null)
    {
        var builder = Builder();
        var catalog = builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("jobs"), Pools = [] }
        });
        if (execution is null)
        {
            builder.Services.AddTransient<DeliveryProof.RecordSignature>();
            catalog.AddWorkflow(DeliveryProof.Delivery());
        }
        else
        {
            builder.Services.AddSingleton(execution);
            builder.Services.AddTransient<ApplySlice>();
            catalog.AddWorkflow(execution.Definition);
        }
        return builder.Build();
    }
}
