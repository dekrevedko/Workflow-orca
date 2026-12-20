using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("AC", "AC-655")]
public sealed class ContractMappingTests
{
    private static readonly EventName Name = EventName.Create("invoice-paid");
    private static readonly WorkflowEventContract<int> Amount =
        WorkflowEventContract<int>.Create(Name, EventContractVersion.Initial);
    private static readonly WorkflowEventContract<long> WiderAmount =
        WorkflowEventContract<long>.Create(Name, EventContractVersion.Initial);

    [Fact]
    [Trait("AC", "AC-656")]
    public async Task Ingress_DoesNotAcquireUnknownEvents_AndAcceptedIdPrecedesLocalCapabilities()
    {
        var token = TestContext.Current.CancellationToken;
        using var stores = DurableTestHosts.CreateSharedInMemoryStores();
        using var first = DurableTestHosts.BuildInMemory(stores);
        using var other = DurableTestHosts.BuildInMemory(stores);
        var ingress = first.GetRequiredService<IWorkflowEventIngress>();
        var unknown = other.GetRequiredService<IWorkflowEventIngress>();
        var correlation = CorrelationId.Create("invoice-321");
        var eventId = EventId.Create("payment-17");
        var id = DefinitionId.New();
        var route = new WorkflowEventRoute.Correlation(id);
        var at = DateTimeOffset.UtcNow;
        var message = WorkflowInboundEvent<int>.Create(Amount, eventId, correlation, null, at, route, 7);
        await Assert.ThrowsAsync<NotSupportedException>(async () => await ingress.AcceptAsync(message, token));
        Assert.False((await stores.InboxStore.GetByEventIdAsync(eventId, token)).HasValue);

        var definition = Workflow.Durable<int>(id, DefinitionVersion.Initial)
            .Init<int>(x => x).Wait(Amount, _ => correlation).End(x => x.Value).Build();
        first.GetRequiredService<IWorkflowDefinitionRegistry>().Register(definition).GetHandleOrThrow();
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(message, token));
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await unknown.AcceptAsync(message, token));
        var changed = WorkflowInboundEvent<long>.Create(WiderAmount, eventId, correlation, null, at, route, 7L);
        Assert.IsType<WorkflowEventAcceptanceRejection.EventConflict>(
            Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(await unknown.AcceptAsync(changed, token)).Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DifferentReadersForOneKey_RejectEntireStagedBatch(bool durable)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var version = DefinitionVersion.Initial;
        var key = CorrelationId.Create("invoice-321");
        if (durable)
        {
            services.AddOrcaCoreInMemoryDurableProvider();
            services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions())
                .AddWorkflow(Workflow.Durable<int>(DefinitionId.New(), version)
                    .Init<int>(v => v).Wait(Amount, _ => key).End().Build())
                .AddWorkflow(Workflow.Durable<int>(DefinitionId.New(), version)
                    .Init<int>(v => v).Wait(WiderAmount, _ => key).End().Build());
        }
        else
        {
            services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                TransientPools = []
            })
                .AddWorkflow(Workflow.Ephemeral<int>(DefinitionId.New(), version)
                    .Init<int>(v => v).Wait(Amount, _ => key).End().Build())
                .AddWorkflow(Workflow.Ephemeral<int>(DefinitionId.New(), version)
                    .Init<int>(v => v).Wait(WiderAmount, _ => key).End().Build());
        }
        using var provider = services.BuildServiceProvider();
        Assert.Throws<WorkflowDefinitionRegistrationConflictException>(() =>
            provider.GetRequiredService<IWorkflowDefinitionRegistry>());
    }

    [Fact]
    public void CallbackOnly_CannotRegisterAWriter()
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreInMemoryDurableProvider();
        services.AddOrcaCoreEventWriter(Amount);
        services.AddOrcaCoreDurableEventIngress();
        using var provider = services.BuildServiceProvider();
        Assert.Throws<NotSupportedException>(() => provider.GetRequiredService<IWorkflowEventIngress>());
    }
}
