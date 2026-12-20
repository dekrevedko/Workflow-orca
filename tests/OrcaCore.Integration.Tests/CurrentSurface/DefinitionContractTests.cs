using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class DefinitionContractTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Issue82_StagedCatalogRejectsConflictingStateRolesBeforeDeduplication(bool durable)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var id = DefinitionId.New();
        var v = DefinitionVersion.Initial;
        if (durable)
        {
            services.AddOrcaCoreInMemoryDurableProvider();
            services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions())
                .AddWorkflow(Workflow.Durable<int>(id, v).Init<string>(int.Parse).End(s => s.Value).Build())
                .AddWorkflow(Workflow.Durable<string>(id, v).Init<string>(x => x).End(s => int.Parse(s.Value)).Build());
        }
        else
        {
            services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                TransientPools = []
            })
                .AddWorkflow(Workflow.Ephemeral<int>(id, v).Init<string>(int.Parse).End(s => s.Value).Build())
                .AddWorkflow(Workflow.Ephemeral<string>(id, v).Init<string>(x => x).End(s => int.Parse(s.Value)).Build());
        }
        using var provider = services.BuildServiceProvider();
        Assert.Throws<WorkflowDefinitionRegistrationConflictException>(() =>
            provider.GetRequiredService<IWorkflowDefinitionRegistry>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue82_DurableRegistryRejectsRoleSwapAndPreservesOriginalBinding(bool swapState)
    {
        using var stores = DurableTestHosts.CreateSharedInMemoryStores();
        using var provider = DurableTestHosts.BuildInMemory(stores);
        var registry = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
        var id = DefinitionId.New();
        var v = DefinitionVersion.Initial;
        var token = TestContext.Current.CancellationToken;
        var key = StartIdempotencyKey.Create("invoice");
        if (swapState)
        {
            var original = Workflow.Durable<int>(id, v).Init<string>(int.Parse).End(s => s.Value).Build();
            var changed = Workflow.Durable<string>(id, v).Init<string>(x => x).End(s => int.Parse(s.Value)).Build();
            var handle = registry.Register(original).GetHandleOrThrow();
            Assert.IsType<WorkflowRegistrationResult<DurableDefinitionHandle<string, int>>.Conflict>(registry.Register(changed));
            Assert.Throws<WorkflowDefinitionNotRegisteredException>(() => registry.GetRequiredHandle(changed.Reference));
            Assert.Same(handle, registry.GetRequiredHandle(original.Reference));
            Assert.Same(handle, registry.Register(original).GetHandleOrThrow());
            var instance = (await handle.StartOrGetAsync("2500", key, token)).GetHandleOrThrow();
            Assert.Equal(2500, await instance.WaitForOutputAsync(token));
            Assert.Equal(2500, await instance.GetStateAsync<int>(token));
        }
        else
        {
            var original = Workflow.Durable<int>(id, v).Init<string>(int.Parse).End(s => s.Value.ToString()).Build();
            var changed = Workflow.Durable<int>(id, v).Init<int>(x => x).End(s => s.Value.ToString()).Build();
            var handle = registry.Register(original).GetHandleOrThrow();
            Assert.IsType<WorkflowRegistrationResult<DurableDefinitionHandle<int, string>>.Conflict>(registry.Register(changed));
            Assert.Throws<WorkflowDefinitionNotRegisteredException>(() => registry.GetRequiredHandle(changed.Reference));
            Assert.Same(handle, registry.GetRequiredHandle(original.Reference));
            Assert.Same(handle, registry.Register(original).GetHandleOrThrow());
            Assert.Equal("2500", await (await handle.StartOrGetAsync("2500", key, token)).WaitForOutputAsync(token));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue82_EphemeralRegistryRejectsRoleSwapAndPreservesOriginalBinding(bool swapState)
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            TransientPools = []
        });
        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
        var id = DefinitionId.New();
        var v = DefinitionVersion.Initial;
        var token = TestContext.Current.CancellationToken;
        var key = StartIdempotencyKey.Create("invoice");
        if (swapState)
        {
            var original = Workflow.Ephemeral<int>(id, v).Init<string>(int.Parse).End(s => s.Value).Build();
            var changed = Workflow.Ephemeral<string>(id, v).Init<string>(x => x).End(s => int.Parse(s.Value)).Build();
            var handle = registry.Register(original).GetHandleOrThrow();
            Assert.IsType<WorkflowRegistrationResult<EphemeralDefinitionHandle<string, int>>.Conflict>(registry.Register(changed));
            Assert.Throws<WorkflowDefinitionNotRegisteredException>(() => registry.GetRequiredHandle(changed.Reference));
            Assert.Same(handle, registry.GetRequiredHandle(original.Reference));
            Assert.Same(handle, registry.Register(original).GetHandleOrThrow());
            var instance = (await handle.StartOrGetAsync("2500", key, token)).GetHandleOrThrow();
            Assert.Equal(2500, await instance.WaitForOutputAsync(token));
            Assert.Equal(2500, await instance.GetStateAsync<int>(token));
        }
        else
        {
            var original = Workflow.Ephemeral<int>(id, v).Init<string>(int.Parse).End(s => s.Value.ToString()).Build();
            var changed = Workflow.Ephemeral<int>(id, v).Init<int>(x => x).End(s => s.Value.ToString()).Build();
            var handle = registry.Register(original).GetHandleOrThrow();
            Assert.IsType<WorkflowRegistrationResult<EphemeralDefinitionHandle<int, string>>.Conflict>(registry.Register(changed));
            Assert.Throws<WorkflowDefinitionNotRegisteredException>(() => registry.GetRequiredHandle(changed.Reference));
            Assert.Same(handle, registry.GetRequiredHandle(original.Reference));
            Assert.Same(handle, registry.Register(original).GetHandleOrThrow());
            Assert.Equal("2500", await (await handle.StartOrGetAsync("2500", key, token)).WaitForOutputAsync(token));
        }
    }

    [Fact]
    [Trait("Container", "PostgreSql")]
    public async Task Issues82And124_IndependentHostsRejectSamePlanRoleSwapsBeforeTerminalRead()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(token);
        using var owner = Worker(db);
        using var contender = Worker(db);
        await Task.WhenAll(owner.StartAsync(token), contender.StartAsync(token));
        var first = owner.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var second = contender.Services.GetRequiredService<IWorkflowDefinitionRegistry>();

        // Neither host staged these definitions. Each conflict must be discovered
        // against the durable catalog, including when JSON values have the same shape.
        var version = DefinitionVersion.Initial;
        var state = DefinitionId.New();
        await Check("state",
            Workflow.Durable<int>(state, version).Init<string>(int.Parse).End(s => s.Value).Build(),
            Workflow.Durable<string>(state, version).Init<string>(s => s).End(s => int.Parse(s.Value)).Build(),
            "2500", 2500, 2500);
        var input = DefinitionId.New();
        await Check("input",
            Workflow.Durable<int>(input, version).Init<string>(int.Parse).End(s => s.Value.ToString()).Build(),
            Workflow.Durable<int>(input, version).Init<int>(i => i).End(s => s.Value.ToString()).Build(),
            "2501", 2501, "2501");
        var nominal = DefinitionId.New();
        await Check("nominal",
            Workflow.Durable<Amount>(nominal, version).Init<Count>(c => new Amount(c.Value)).End(s => s.Value.Value).Build(),
            Workflow.Durable<Count>(nominal, version).Init<Amount>(a => new Count(a.Value)).End(s => s.Value.Value).Build(),
            new Count(25), new Amount(25), 25);
        await Task.WhenAll(owner.StopAsync(token), contender.StopAsync(token));

        async Task Check<TInput, TChanged, TState, TOutput>(string name,
            DurableWorkflowDefinition<TInput, TOutput> original,
            DurableWorkflowDefinition<TChanged, TOutput> changed,
            TInput value, TState expectedState, TOutput expectedOutput)
        {
            Assert.Equal(original.DefinitionFingerprint, changed.DefinitionFingerprint);
            var accepted = first.Register(original).GetHandleOrThrow();
            var prior = (await accepted.StartOrGetAsync(value, StartIdempotencyKey.Create(name), token)).GetHandleOrThrow();
            Assert.Equal(expectedOutput, await prior.WaitForOutputAsync(token));
            var conflict = Assert.IsType<WorkflowRegistrationResult<DurableDefinitionHandle<TChanged, TOutput>>.Conflict>(
                second.Register(changed));
            Assert.Equal(original.DefinitionId, conflict.Error.DefinitionId);
            Assert.Throws<WorkflowDefinitionNotRegisteredException>(() => second.GetRequiredHandle(changed.Reference));
            var compatible = second.Register(original).GetHandleOrThrow();
            var reopened = await compatible.GetInstanceAsync(prior.InstanceId, token);
            Assert.Equal(expectedState, await reopened.GetStateAsync<TState>(token));
            Assert.Equal(expectedOutput, await reopened.WaitForOutputAsync(token));
        }
    }

    public sealed record Amount(int Value);
    public sealed record Count(int Value);

    private static IHost Worker(PostgreSqlContainer db)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions());
        return builder.Build();
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
