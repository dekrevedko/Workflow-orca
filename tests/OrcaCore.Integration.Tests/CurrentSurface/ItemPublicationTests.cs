using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class ItemPublicationTests
{
    public sealed record Receipt(int Cents);

    private static readonly WorkflowEventContract<Receipt> Contract =
        WorkflowEventContract<Receipt>.Create(EventName.Create("receipt"), EventContractVersion.Initial);
    private static readonly CorrelationId Invoice = CorrelationId.Create("invoice");

    [Theory]
    [InlineData("ordinary")]
    [InlineData("conditional")]
    [InlineData("leased")]
    public async Task Issue83_DispatchesTypedReceiptDefinedOnlyInsideItem(string placement)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var pool = ResourcePoolName.Create("posting");
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool));
        var end = Workflow.Durable<int[]>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int[]>(values => values)
            .ForEach<int, int, int>(s => s.Value, ForEachOptions.Create(20, 2), item => item.Item, body =>
            {
                if (placement == "leased")
                    body.AcquireResources(request, b => b.Publish(Contract, _ => Invoice, s => new Receipt(s.Value)));
                else if (placement == "conditional")
                    body.If(s => s.Value > 0, b => b.Publish(Contract, _ => Invoice, s => new Receipt(s.Value)));
                else
                    body.Publish(Contract, _ => Invoice, s => new Receipt(s.Value));
                body.Return(s => s.Value);
            })
            .WhenAll((parent, results) => parent.Value)
            .End(s => s.Value.Sum());
        Assert.True(end.TryBuild().IsValid);
        var flow = end.Build();
        var sink = new Sink();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddOrcaCoreEventWriter(Contract);
        builder.Services.AddSingleton<IWorkflowEventDispatcher>(sink);
        builder.Services.AddOrcaCoreInMemoryDurableProvider();
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("items"),
                Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromMinutes(5))]
            }
        }).AddWorkflow(flow);
        using var host = builder.Build();
        await host.StartAsync(token);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var started = await handle.StartOrGetAsync([10, 20, 30], StartIdempotencyKey.Create("batch"), token);
        Assert.Equal(60, await started.WaitForOutputAsync(token));
        while (sink.Messages.Count < 3) await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
        await host.StopAsync(token);
        Assert.Equal(new[] { 10, 20, 30 }, sink.Messages.Values.Select(m => m.GetPayload(Contract).Cents).Order());
    }

    [Fact]
    public void Issue83_UnsupportedItemPayloadReportsItsNestedLocation()
    {
        var bad = WorkflowEventContract<Action>.Create(EventName.Create("bad"), EventContractVersion.Initial);
        var end = Workflow.Durable<int[]>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int[]>(values => values)
            .ForEach<int, int, int>(s => s.Value, ForEachOptions.Create(20, 2), item => item.Item,
                body => body.If(_ => true, b => b.Publish(bad, _ => Invoice, _ => () => { })).Return(s => s.Value))
            .WhenAll((parent, results) => parent.Value).End();
        var checkedResult = end.TryBuild();
        Assert.False(checkedResult.IsValid);
        var diagnostic = Assert.Single(checkedResult.Diagnostics);
        Assert.Equal("SFE-TYPE-002", diagnostic.Code);
        Assert.EndsWith("/n:00000001/n:00000000/if:true/n:00000000", diagnostic.Location.Value);
        var thrown = Assert.Throws<WorkflowDefinitionException>(() => end.Build());
        Assert.Equal(diagnostic.Location.Value, Assert.Single(thrown.Diagnostics).Location.Value);
    }

    private sealed class Sink : IWorkflowEventDispatcher
    {
        public ConcurrentDictionary<string, WorkflowOutboundEvent> Messages { get; } = new();
        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
        {
            Messages.TryAdd(message.EventId.Value, message);
            return ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.Succeeded());
        }
    }
}
