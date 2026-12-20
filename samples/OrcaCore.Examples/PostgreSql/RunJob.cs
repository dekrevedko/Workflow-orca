using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;

namespace OrcaCore.Examples.PostgreSql;

public static class RunJob
{
    public static async Task<string> RunAsync(SqlJob job, string connectionString, CancellationToken token)
    {
        // Use a fresh namespace for the workflow tables and the synthetic business data.
        var schema = $"sample_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
        await using var data = NpgsqlDataSource.Create(settings.ConnectionString);
        await using var seed = data.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE job_receipt (
                batch text NOT NULL, slice integer NOT NULL, operation text NOT NULL,
                PRIMARY KEY (batch, slice)
            );
            {job.Seed}
            """);
        await seed.ExecuteNonQueryAsync(token);

        var store = new JobStore(data, job);
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(store).AddTransient<ApplySlice>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(
            new PostgreSqlDurableProviderOptions(settings.ConnectionString, schema));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("jobs"), Pools = [] }
        }).AddWorkflow(store.Definition);

        using var host = builder.Build();
        await host.StartAsync(token);
        try
        {
            var workflow = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                .GetRequiredHandle(store.Definition.Reference);
            var start = await workflow.StartOrGetAsync(job.Slices(), StartIdempotencyKey.Create(job.Batch), token);
            var applied = await start.GetHandleOrThrow().WaitForOutputAsync(token);
            await using var summary = data.CreateCommand(job.Summary);
            var result = await summary.ExecuteScalarAsync(token);
            return $"{result}{Environment.NewLine}Committed slices: {applied}   Schema: {schema}";
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}
