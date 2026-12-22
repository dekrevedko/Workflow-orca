using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class DefinitionOwnershipTests
{
    [Fact]
    [Trait("AC", "AC-307")]
    [Trait("AC", "DR-AC-009")]
    public async Task Issue124_ConflictingCatalogCannotPoisonAnotherWorkersContinuationOrBindAPartialBatch()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        // The independent key sorts first so a conflict must roll back an earlier insert.
        var other = DefinitionId.Parse("01111111-1111-7111-8111-111111111111");
        var id = DefinitionId.Parse("02222222-2222-7222-8222-222222222222");
        var original = Plan(id, true);
        var changed = Plan(id, false);
        using var owner = Worker(db, original);
        await owner.StartAsync(ct);
        var registry = owner.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var handle = registry.GetRequiredHandle(original.Reference);
        var pending = await handle.StartOrGetAsync(125, StartIdempotencyKey.Create("first"), ct);
        using var incompatible = Worker(db, Plan(other, false), changed);
        var error = await Assert.ThrowsAsync<WorkflowDefinitionRegistrationConflictException>(
            () => incompatible.StartAsync(ct));
        Assert.Equal(id, error.Conflict.DefinitionId);
        Assert.Equal(original.DefinitionFingerprint, error.Conflict.ExistingFingerprint);
        Assert.Equal(changed.DefinitionFingerprint, error.Conflict.AttemptedFingerprint);
        Assert.Equal(125, await pending.WaitForOutputAsync(ct));
        registry.Register(Plan(other, true)).GetHandleOrThrow();
        await owner.StopAsync(ct);

        using var restarted = Worker(db, original);
        await restarted.StartAsync(ct);
        var reopened = restarted.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        Assert.Equal(pending.GetHandleOrThrow().InstanceId, (await reopened.GetRequiredHandle(original.Reference)
            .StartOrGetAsync(125, StartIdempotencyKey.Create("first"), ct)).GetHandleOrThrow().InstanceId);
        var version = Plan(id, false, 2);
        var next = reopened.Register(version).GetHandleOrThrow();
        Assert.Equal(9, await (await next.StartOrGetAsync(9, StartIdempotencyKey.Create("second"), ct))
            .WaitForOutputAsync(ct));
        await restarted.StopAsync(ct);
    }

    [Fact]
    public async Task Issue124_SimultaneousRegistrationsOnEmptyStoreElectOneStructure()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        using var a = Worker(db);
        using var b = Worker(db);
        await Task.WhenAll(a.StartAsync(ct), b.StartAsync(ct));
        var id = DefinitionId.New();
        var workers = new[] { a, b }.Select(x => x.Services.GetRequiredService<IWorkflowDefinitionRegistry>()).ToArray();
        var plans = new[] { Plan(id, true), Plan(id, false) };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = workers.Select(async (registry, i) =>
        {
            await start.Task.WaitAsync(ct);
            return registry.Register(plans[i]);
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(jobs);
        var rejected = Assert.Single(results.OfType<WorkflowRegistrationResult<DurableDefinitionHandle<int, int>>.Conflict>());
        var winner = Assert.Single(plans, p => p.DefinitionFingerprint.Equals(rejected.Error.ExistingFingerprint));
        foreach (var worker in workers) worker.Register(winner).GetHandleOrThrow();
        await Task.WhenAll(a.StopAsync(ct), b.StopAsync(ct));
    }

    private static DurableWorkflowDefinition<int, int> Plan(DefinitionId id, bool delayed, int version = 1)
    {
        var builder = Workflow.Durable<int>(id, new DefinitionVersion(version)).Init<int>(x => x);
        return (delayed ? builder.Delay(TimeSpan.FromSeconds(2)) : builder).End(s => s.Value).Build();
    }

    private static IHost Worker(PostgreSqlContainer db, params DurableWorkflowDefinition<int, int>[] plans)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        var engine = builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions());
        foreach (var plan in plans) engine.AddWorkflow(plan);
        return builder.Build();
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
