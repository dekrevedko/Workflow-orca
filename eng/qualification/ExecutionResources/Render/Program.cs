using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

if (args is not ([] or ["--reject"])) throw new ArgumentException("Use --reject for verified rejection.");
bool reject = args.Length == 1;
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var token = deadline.Token;
await using var server = new PostgreSqlBuilder("postgres:17-alpine").Build();
await server.StartAsync(token);
await using var data = NpgsqlDataSource.Create(server.GetConnectionString());
await using (var setup = data.CreateCommand("""
    create table render_job (
        job text primary key, ticket text unique not null, correlation uuid unique not null,
        outcome text not null check (outcome in ('running','rejected','finished'))
    )
    """))
    await setup.ExecuteNonQueryAsync(token);

var gpu = ResourcePoolName.Create("licensed-gpu");
var job = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
    .Init<string>(id => id)
    .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(gpu)),
        scope => scope.Then<SubmitRender>())
    .End(s => s.Value).Build();
var farm = new RenderFarm(data, reject);
var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Services.AddSingleton(farm).AddTransient<SubmitRender>()
    .AddSingleton(new ProtectedEffectPolicy(typeof(SubmitRender), farm.Issuer))
    .AddSingleton<IProtectedEffectReader>(farm);
builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(server.GetConnectionString(), "public"));
builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
{
    StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
    ResourcePools = new()
    {
        PartitionId = ResourceGovernancePartitionId.Create("studio"),
        Pools = [DurableResourcePoolDefinition.Create(gpu, 1, TimeSpan.FromMinutes(10))]
    }
}).AddWorkflow(job);
using var host = builder.Build();
await host.StartAsync(token);
try
{
    const string id = "movie-17-shot-4-v3";
    var app = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(job.Reference);
    var run = (await app.StartOrGetAsync(id, StartIdempotencyKey.Create(id), token)).GetHandleOrThrow();
    var pools = host.Services.GetRequiredService<IDurableResourcePoolManagement>();
    var diagnostics = host.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
    var lease = await farm.Ticket.Task.WaitAsync(token);
    var expected = reject ? DurableResourceLeaseObligationStatus.Released : DurableResourceLeaseObligationStatus.Quarantined;
    while ((await diagnostics.GetAsync(lease, token))?.Status != expected)
        await Task.Delay(TimeSpan.FromMilliseconds(100), token);
    var pool = await pools.GetAsync(gpu, token);
    Console.WriteLine($"Job {id} in workflow {run.InstanceId} reached {expected}, reserved {pool.ReservedUnits}.");
    if (pool.ReservedUnits != (reject ? 0 : 1) || farm.Calls != 1)
        throw new InvalidOperationException("Unexpected render accounting.");

    if (!reject)
    {
        // This trusted control client has exclusive knowledge of the one render.
        // A missing reply, missing row or active GPU can never justify confirmation.
        if (await farm.StoppedAsync(id, lease, token)) throw new InvalidOperationException("Still running.");
        await farm.FinishAsync(id, token);
        if (!await farm.StoppedAsync(id, lease, token)) throw new InvalidOperationException("Missing terminal evidence.");
        var recovery = host.Services.GetRequiredService<IDurableResourceLeaseRecovery>();
        var confirmation = StopConfirmationId.Create($"render-finished-{id}");
        var result = await recovery.ConfirmProtectedWorkStoppedAsync(lease, confirmation, token);
        var replay = await recovery.ConfirmProtectedWorkStoppedAsync(lease, confirmation, token);
        if (result != ProtectedWorkStopConfirmationStatus.Released ||
            replay != ProtectedWorkStopConfirmationStatus.AlreadyConfirmed)
            throw new InvalidOperationException($"Confirmation {result}, replay {replay}.");
        Console.WriteLine($"Verified stop {result}, replay {replay}.");
    }
    pool = await pools.GetAsync(gpu, token);
    if (pool.ReservedUnits != 0 || pool.QueuedRequestCount != 0 ||
        (await diagnostics.GetAsync(lease, token))?.Status != DurableResourceLeaseObligationStatus.Released)
        throw new InvalidOperationException("GPU did not drain.");
    Console.WriteLine("Final reserved 0, queued 0.");
}
finally { await host.StopAsync(CancellationToken.None); }

sealed class SubmitRender(RenderFarm farm) : IStep<string>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
    {
        var lease = context.ResourceLease ?? throw new InvalidOperationException("The GPU ticket is required.");
        await farm.SubmitAsync(context.State, lease.ProtectionToken, ProtectedEffectQuery.CurrentCorrelation, token);
        throw new IOException("Lost the submit response.");
    }
}

// This sample owns all effects and simulates the farm in a separate business table.
// In production authenticate the remote service and use separate reader credentials.
sealed class RenderFarm(NpgsqlDataSource data, bool reject) : IProtectedEffectReader
{
    public ProtectedEffectIssuer Issuer { get; } = new("studio", 1, "render-only-v1");
    public TaskCompletionSource<LeaseProtectionToken> Ticket { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Calls;

    public async Task SubmitAsync(string id, LeaseProtectionToken lease, Guid correlation, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        await using var command = data.CreateCommand("insert into render_job values ($1,$2,$3,$4)");
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(lease.Value);
        command.Parameters.AddWithValue(correlation);
        command.Parameters.AddWithValue(reject ? "rejected" : "running");
        await command.ExecuteNonQueryAsync(token);
        Ticket.TrySetResult(lease);
    }

    public async ValueTask<ProtectedEffectEvidence?> ReadAsync(ProtectedEffectQuery query, CancellationToken token)
    {
        if (!query.Failed || query.Submission is not null) return null;
        await using var lookup = data.CreateCommand(
            "select job from render_job where correlation=$1 and outcome='rejected'");
        lookup.Parameters.AddWithValue(query.Correlation);
        if (await lookup.ExecuteScalarAsync(token) is not string id) return null;
        return new(Issuer, query.Correlation, query.OccurrenceDigest, ProtectedEffectVerdict.Rejected,
            id, $"render_job/{id}");
    }

    public async Task FinishAsync(string id, CancellationToken token)
    {
        await using var change = data.CreateCommand(
            "update render_job set outcome='finished' where job=$1 and outcome='running'");
        change.Parameters.AddWithValue(id);
        if (await change.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Unknown render.");
    }

    public async Task<bool> StoppedAsync(string id, LeaseProtectionToken lease, CancellationToken token)
    {
        await using var query = data.CreateCommand(
            "select outcome from render_job where job=$1 and ticket=$2");
        query.Parameters.AddWithValue(id);
        query.Parameters.AddWithValue(lease.Value);
        return await query.ExecuteScalarAsync(token) is "finished";
    }
}
