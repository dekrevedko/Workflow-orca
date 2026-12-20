using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class ProtectedPredicateTests
{
    private static readonly ResourcePoolName Press = ResourcePoolName.Create("press");
    private static readonly ResourcePoolName Crane = ResourcePoolName.Create("crane");
    private static readonly ResourceLeaseRequest Pair = ResourceLeaseRequest.Create(
        ResourceLeaseRequirement.Require(Press), ResourceLeaseRequirement.Require(Crane));


    private sealed class Probe : IStep<int>, IDisposable
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Continue = new();
        public int Predicates;
        public int Steps;
        public int Merges;

        public bool Fail()
        {
            Interlocked.Increment(ref Predicates);
            Entered.TrySetResult();
            if (!Continue.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Predicate gate failed.");
            throw new InvalidOperationException("Route unavailable.");
        }

        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Steps);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }

        public void Dispose() => Continue.Dispose();
    }

    [Theory]
    [InlineData("root")]
    [InlineData("branch")]
    [InlineData("item")]
    [Trait("KnownIssue", "139")]
    public async Task PredicateFailureMustReleaseBeforeConsumption(string position)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(75));
        var ct = budget.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        using var probe = new Probe();
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        var flow = position switch
        {
            "root" => start.AcquireResources(Pair, lease => lease.If(_ => probe.Fail(), yes => yes.Then<Probe>()))
                .End(s => s.Value).Build(),
            "branch" => start.Parallel<int>(branches => branches
                .Branch<int>(AuthoredBranchId.Create("route"), s => s.Value,
                    b => b.AcquireResources(Pair, lease => lease.If(_ => probe.Fail(), yes => yes.Then<Probe>()))
                        .Return(s => s.Value))
                .Branch<int>(AuthoredBranchId.Create("peer"), s => s.Value, b => b.Return(s => s.Value)))
                .WhenAllOutcomes((s, results) =>
                {
                    Interlocked.Increment(ref probe.Merges);
                    Assert.IsType<BranchOutcome<int>.Failed>(results[0]);
                    Assert.IsType<BranchOutcome<int>.Succeeded>(results[1]);
                    return s.Value;
                }).End(s => s.Value).Build(),
            _ => start.ForEach<int, int, int>(_ => new[] { 1 }, ForEachOptions.Create(1, 1), item => item.Item,
                    b => b.AcquireResources(Pair, lease => lease.If(_ => probe.Fail(), yes => yes.Then<Probe>()))
                        .Return(s => s.Value))
                .WhenAllOutcomes((s, results) =>
                {
                    Interlocked.Increment(ref probe.Merges);
                    Assert.IsType<ForEachItemOutcome<int>.Failed>(Assert.Single(results));
                    return s.Value;
                }).End(s => s.Value).Build()
        };
        using var first = Worker(db, flow, probe);
        using var peer = Worker(db, flow, probe);
        await first.StartAsync(ct);
        await peer.StartAsync(ct);
        var owner = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var other = peer.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var launch = Task.Run(async () => await owner.StartOrGetAsync(1, StartIdempotencyKey.Create(position), ct), ct);
        await probe.Entered.Task.WaitAsync(ct);
        var held = await SingleAsync(peer, ct);
        var observer = await other.GetInstanceAsync(held.InstanceId, ct);
        await using var sql = new NpgsqlConnection(db.GetConnectionString());
        await sql.OpenAsync(ct);
        await using var tx = await sql.BeginTransactionAsync(ct);
        try
        {
            await using var hold = new NpgsqlCommand("lock table orcacore_resource_governance_records in share mode", sql, tx);
            await hold.ExecuteNonQueryAsync(ct);
            probe.Continue.Set();
            await using var blocked = new NpgsqlCommand("""
                select exists (select 1 from pg_locks where relation = 'orcacore_resource_governance_records'::regclass
                    and mode = 'RowExclusiveLock' and not granted)
                """, sql, tx);
            while (await blocked.ExecuteScalarAsync(ct) is not true)
                await Task.Delay(TimeSpan.FromMilliseconds(15), TimeProvider.System, ct);
            await AssertReservedAsync(peer, 1, ct);
            var pending = await observer.GetSnapshotAsync(ct);
            Assert.Null(pending.CompletedAt);
            Assert.Equal(0, probe.Merges);
            Assert.Equal(0, probe.Steps);
        }
        finally
        {
            probe.Continue.Set();
            await tx.RollbackAsync(CancellationToken.None);
        }
        await launch;
        while ((await observer.GetSnapshotAsync(ct)).CompletedAt is null)
            await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
        var final = await observer.GetSnapshotAsync(ct);
        Assert.Equal(position == "root" ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.Completed, final.Status);
        if (position == "root") Assert.Equal("WF-STEP-UNHANDLED", final.Failure?.Code);
        Assert.Equal(position == "root" ? 0 : 1, probe.Merges);
        Assert.Equal(1, probe.Predicates);
        Assert.Equal(0, probe.Steps);
        await AssertReservedAsync(peer, 0, ct);
        var released = await peer.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(held.ProtectionToken, ct);
        Assert.Equal(DurableResourceLeaseObligationStatus.Released, Assert.IsType<DurableResourceLeaseObligationSnapshot>(released).Status);
        Assert.Equal(held.Tickets.Select(t => t.TicketId), released!.Tickets.Select(t => t.TicketId));
        await first.StopAsync(ct);
        await peer.StopAsync(ct);
    }

    private static async Task<DurableResourceLeaseObligationSnapshot> SingleAsync(IHost host, CancellationToken ct)
    {
        var rows = new List<DurableResourceLeaseObligationSnapshot>();
        await foreach (var lease in host.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>().EnumerateOutstandingAsync(ct))
            rows.Add(lease);
        return Assert.Single(rows);
    }

    private static async Task AssertReservedAsync(IHost host, int expected, CancellationToken ct)
    {
        var pools = host.Services.GetRequiredService<IDurableResourcePoolManagement>();
        Assert.Equal(expected, (await pools.GetAsync(Press, ct)).ReservedUnits);
        Assert.Equal(expected, (await pools.GetAsync(Crane, ct)).ReservedUnits);
    }

    private static IHost Worker(PostgreSqlContainer db, DurableWorkflowDefinition<int, int> flow, Probe probe)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(probe);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("warehouse"),
                Pools = [
                    DurableResourcePoolDefinition.Create(Press, 1, TimeSpan.FromMinutes(10)),
                    DurableResourcePoolDefinition.Create(Crane, 1, TimeSpan.FromMinutes(10))]
            }
        }).AddWorkflow(flow);
        return builder.Build();
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
}
