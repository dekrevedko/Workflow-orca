using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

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
}
