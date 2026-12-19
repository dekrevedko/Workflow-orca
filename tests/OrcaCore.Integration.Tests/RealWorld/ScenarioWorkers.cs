using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.RealWorld;

// One PostgreSQL server per test class and one database per scenario, so a worker
// never claims work that belongs to a definition another scenario registered.
public sealed class ScenarioDatabase : IAsyncLifetime
{
    private readonly PostgreSqlContainer server = new PostgreSqlBuilder("postgres:17-alpine")
        .WithCommand("-c", "max_connections=300").Build();
    private int created;

    public async ValueTask InitializeAsync() => await server.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await server.DisposeAsync();

    internal async Task<string> CreateAsync(CancellationToken token)
    {
        var name = $"scenario_{Interlocked.Increment(ref created)}";
        await using var connection = new NpgsqlConnection(server.GetConnectionString());
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await command.ExecuteNonQueryAsync(token);
        return new NpgsqlConnectionStringBuilder(server.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

internal sealed class WorkerGroup(string connection, Action<OrcaCoreDurableEngineBuilder> workflows) : IAsyncDisposable
{
    private readonly List<IHost> workers = [];

    internal Action<IServiceCollection>? Services { get; init; }

    // DAG hosting must be added after the durable engine.
    internal Action<IServiceCollection>? AfterEngine { get; init; }

    internal IReadOnlyList<DurableResourcePoolDefinition> Pools { get; init; } = [];

    internal IHost this[int index] => workers[index % workers.Count];

    internal async Task<IHost> AddAsync(CancellationToken token)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, "public"));
        Services?.Invoke(builder.Services);
        workflows(builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("scenario"), Pools = Pools }
        }));
        AfterEngine?.Invoke(builder.Services);
        var worker = builder.Build();
        await worker.StartAsync(token);
        workers.Add(worker);
        return worker;
    }

    internal async Task StopAsync(IHost worker)
    {
        workers.Remove(worker);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await worker.StopAsync(limit.Token);
        worker.Dispose();
    }

    // Disposal without StopAsync: the worker gets no chance to drain or release its claims.
    internal void Abandon(IHost worker)
    {
        workers.Remove(worker);
        worker.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in workers.ToArray()) await StopAsync(worker);
    }
}

internal static class Scenario
{
    internal static CancellationTokenSource Budget(int seconds = 90)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        return budget;
    }

    // Stands in for real work or an external delay. Never used to wait for an engine result.
    internal static Task Takes(int milliseconds, CancellationToken token = default) =>
        Task.Delay(TimeSpan.FromMilliseconds(milliseconds), TimeProvider.System, token);

    internal static IWorkflowDefinitionRegistry Registry(this IHost worker) =>
        worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>();

    internal static async Task<WorkflowInstanceHandle<TOutput>> StartAsync<TInput, TOutput>(this IHost worker,
        DurableWorkflowDefinition<TInput, TOutput> definition, TInput input, string key, CancellationToken token)
    {
        while (true)
        {
            try
            {
                return (await worker.Registry().GetRequiredHandle(definition.Reference)
                    .StartOrGetAsync(input, StartIdempotencyKey.Create(key), token)).GetHandleOrThrow();
            }
            // The workflow has started, but the call can still throw (issue #88). The same key returns the same workflow.
            catch (InvalidOperationException error) when (error.Message.Contains("already has a running durable business step", StringComparison.Ordinal))
            {
                await Takes(50, token);
            }
        }
    }

    internal static ValueTask<WorkflowEventAcceptanceResult> SendAsync<TPayload>(this IHost worker,
        WorkflowEventContract<TPayload> contract, string eventId, string correlation, WorkflowEventRoute route,
        TPayload payload, CancellationToken token) =>
        worker.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(WorkflowInboundEvent<TPayload>.Create(
            contract, EventId.Create(eventId), CorrelationId.Create(correlation), null, DateTimeOffset.UtcNow, route, payload), token);

    // Returns the terminal snapshot whether or not the workflow produced an output.
    internal static async Task<(TOutput? Output, WorkflowInstanceSnapshot Snapshot)> SettleAsync<TOutput>(
        this WorkflowInstanceHandle<TOutput> instance, CancellationToken token)
    {
        try
        {
            var output = await instance.WaitForOutputAsync(token);
            return (output, await instance.GetSnapshotAsync(token));
        }
        catch (WorkflowOutputUnavailableException)
        {
            return (default, await instance.GetSnapshotAsync(token));
        }
    }

    internal static async Task Eventually(Func<Task<bool>> condition, CancellationToken token)
    {
        while (!await condition()) await Takes(50, token);
    }
}
