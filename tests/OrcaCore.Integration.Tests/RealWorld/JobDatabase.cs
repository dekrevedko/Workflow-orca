using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore.Examples;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.RealWorld;

// Each test class owns a PostgreSQL container. Only these fixtures supply SQL and connection strings.
public sealed class JobDatabase : IAsyncLifetime
{
    private readonly PostgreSqlContainer database = new PostgreSqlBuilder("postgres:17-alpine").Build();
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

    internal IHost Worker(JobExecution? execution = null)
    {
        var builder = Builder();
        var catalog = builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("jobs"), Pools = [] }
        });
        if (execution is null)
        {
            builder.Services.AddTransient<RealWorldExamples.RecordSignature>();
            catalog.AddWorkflow(RealWorldExamples.Delivery());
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

internal sealed record SqlJob(string Batch, string Seed, string Apply, string Verify);
internal sealed record Slice(string Batch, int Number, bool Applied = false);
internal sealed record Schedule(Slice[] Slices, int Applied = 0);

internal sealed class JobExecution(JobDatabase database, SqlJob job, bool enterprise)
{
    private int beforeCommit;
    private int afterCommit;

    // The batch identifies an immutable source snapshot. The workflow start key identifies one execution.
    internal DurableWorkflowDefinition<Slice[], int> Definition { get; } = Build(enterprise);

    private static DurableWorkflowDefinition<Slice[], int> Build(bool enterprise)
    {
        if (!enterprise)
            return Workflow.Durable<Slice>(DefinitionId.Parse("84d743e2-9543-4a14-81e5-fbd39d901004"), DefinitionVersion.Initial)
                .Init<Slice[]>(input => input.Single())
                .Then<ApplySlice>().WithRetry(3)
                .End(s => s.Value.Applied ? 1 : 0)
                .Build();

        return Workflow.Durable<Schedule>(DefinitionId.Parse("84d743e2-9543-4a14-81e5-fbd39d901005"), DefinitionVersion.Initial)
            .Init<Slice[]>(input => new Schedule(input))
            .ForEach<Slice, Slice, bool>(s => s.Value.Slices, ForEachOptions.Create(maxItems: 4, maxConcurrency: 2),
                item => item.Item, body => body.Then<ApplySlice>().WithRetry(3).Return(s => s.Value.Applied))
            .WhenAll((s, results) => s.Value with { Applied = results.Count(r => r.Result) })
            .End(s => s.Value.Applied)
            .Build();
    }

    internal async Task<bool> ApplyAsync(Slice slice, StepOperationId operation, CancellationToken token)
    {
        if (slice.Batch != job.Batch) throw new InvalidOperationException("Unexpected source snapshot.");
        await using var connection = await database.Data.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var claim = new NpgsqlCommand("""
            INSERT INTO job_receipt(batch, slice, operation) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING
            """, connection, transaction);
        claim.Parameters.AddWithValue(slice.Batch);
        claim.Parameters.AddWithValue(slice.Number);
        claim.Parameters.AddWithValue(operation.Value);
        if (await claim.ExecuteNonQueryAsync(token) == 0)
        {
            // A retry of the original operation recovers its success. A different run skips this slice.
            await using var existing = new NpgsqlCommand(
                "SELECT operation FROM job_receipt WHERE batch=$1 AND slice=$2", connection, transaction);
            existing.Parameters.AddWithValue(slice.Batch);
            existing.Parameters.AddWithValue(slice.Number);
            var owner = (string?)await existing.ExecuteScalarAsync(token);
            await transaction.CommitAsync(token);
            return owner == operation.Value;
        }

        await using var apply = new NpgsqlCommand(job.Apply, connection, transaction);
        if (enterprise)
        {
            apply.Parameters.AddWithValue("lo", 250 * slice.Number + 1);
            apply.Parameters.AddWithValue("hi", 250 * (slice.Number + 1));
        }
        await apply.ExecuteNonQueryAsync(token);

        // Kill the first attempt after all writes. Disposing the transaction must roll them back together.
        if (slice.Number == 0 && Interlocked.Exchange(ref beforeCommit, 1) == 0)
            throw new IOException("Simulated disconnect before commit.");

        await transaction.CommitAsync(token);
        // The next attempt sees a receipt even though the engine never received success.
        if (slice.Number == 0 && Interlocked.Exchange(ref afterCommit, 1) == 0)
            throw new IOException("Simulated lost commit acknowledgement.");
        return true;
    }

    internal async Task CheckAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var seed = database.Data.CreateCommand(job.Seed);
        await seed.ExecuteNonQueryAsync(token);
        using var host = database.Worker(this);
        await host.StartAsync(token);
        try
        {
            var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(Definition.Reference);
            var slices = Enumerable.Range(0, enterprise ? 4 : 1).Select(i => new Slice(job.Batch, i)).ToArray();
            async Task<int> Submit(string key)
            {
                var start = await handle.StartOrGetAsync(slices, StartIdempotencyKey.Create($"{job.Batch}-{key}"), token);
                var accepted = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(start);
                Assert.False(accepted.WasExisting);
                return await accepted.Handle.WaitForOutputAsync(token);
            }

            // Two schedulers submit the same import under distinct start keys.
            var winners = await Task.WhenAll(Submit("scheduler"), Submit("operator"));
            Assert.Equal(slices.Length, winners.Sum());
            await Verify("competing starts");
            Assert.Equal(0, await Submit("rerun"));
            await Verify("rerun");

            async Task Verify(string pass)
            {
                Assert.Equal(1, beforeCommit);
                Assert.Equal(1, afterCommit);
                await using var receipts = database.Data.CreateCommand("SELECT count(*) FROM job_receipt WHERE batch = $1");
                receipts.Parameters.AddWithValue(job.Batch);
                Assert.Equal((long)slices.Length, await receipts.ExecuteScalarAsync(token));
                await using var verify = database.Data.CreateCommand(job.Verify);
                Assert.True((bool)(await verify.ExecuteScalarAsync(token))!, $"{job.Batch} failed after {pass}.");
            }
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }
}

internal sealed class ApplySlice(JobExecution execution) : IStep<Slice>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<Slice> context, CancellationToken token)
    {
        var applied = await execution.ApplyAsync(context.State, context.Execution.OperationId, token);
        context.ReplaceState(context.State with { Applied = applied });
        return new StepResult.Completed();
    }
}
