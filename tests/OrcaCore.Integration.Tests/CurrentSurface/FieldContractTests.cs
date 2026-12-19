using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;
using Line = (string Sku, int Qty);

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class FieldContractTests
{
    private static readonly WorkflowEventContract<Line> Contract =
        WorkflowEventContract<Line>.Create(EventName.Create("line"), EventContractVersion.Initial);

    [Theory]
    [InlineData("input")]
    [InlineData("durable-input")]
    [InlineData("state")]
    [InlineData("item")]
    [InlineData("branch")]
    [InlineData("event")]
    [InlineData("output")]
    public void Issue114_RejectsUnencodedMembersBeforeOwnership(string role)
    {
        var id = DefinitionId.New();
        var version = DefinitionVersion.Initial;
        var diagnostics = role switch
        {
            "input" => Workflow.Ephemeral<int>(id, version).Init<Line>(x => x.Qty).End().TryBuild().Diagnostics,
            "durable-input" => Workflow.Durable<int>(id, version).Init<Line>(x => x.Qty).End().TryBuild().Diagnostics,
            "state" => Workflow.Ephemeral<Order>(id, version).Init<int>(x => new Order { Cents = x })
                .End(s => s.Value.Cents).TryBuild().Diagnostics,
            "item" => Workflow.Durable<int>(id, version).Init<int>(x => x)
                .ForEach<Line, int, int>(_ => new Line[] { ("bolt", 4) }, ForEachOptions.Create(2, 1),
                    i => i.Item.Qty, b => b.Return(s => s.Value)).WhenAll((s, _) => s.Value).End().TryBuild().Diagnostics,
            "branch" => Workflow.Ephemeral<int>(id, version).Init<int>(x => x)
                .Parallel<Line>(branches => branches
                    .Branch<int>(AuthoredBranchId.Create("first"), s => s.Value, b => b.Return(s => ("bolt", s.Value)))
                    .Branch<int>(AuthoredBranchId.Create("other"), s => s.Value, b => b.Return(s => ("nut", s.Value))))
                .WhenAll((s, _) => s.Value).End().TryBuild().Diagnostics,
            "event" => Workflow.Durable<int>(id, version).Init<int>(x => x)
                .Wait(Contract, _ => CorrelationId.Create("order")).End().TryBuild().Diagnostics,
            _ => Workflow.Durable<int>(id, version).Init<int>(x => x).End(s => ("bolt", s.Value)).TryBuild().Diagnostics
        };
        Assert.Contains(diagnostics, d => d.Code == "SFE-TYPE-002" &&
            d.Message.Contains(role == "state" ? "Cents" : "Item1", StringComparison.Ordinal));
    }

    [Fact]
    public void Issue114_InboundPayloadCannotCollapseBeforeEventIdentityCheck()
    {
        var route = new WorkflowEventRoute.Correlation(DefinitionId.New());
        foreach (var line in new Line[] { ("bolt", 4), ("nut", 9) })
            Assert.ThrowsAny<NotSupportedException>(() => WorkflowInboundEvent<Line>.Create(Contract,
                EventId.Create("same"), CorrelationId.Create("order"), null, DateTimeOffset.UnixEpoch, route, line));
    }

    [Fact]
    public async Task Issue114_IncludedFieldSurvivesAndDistinguishesStartFacts()
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            TransientPools = []
        });
        using var provider = services.BuildServiceProvider();
        var flow = Workflow.Ephemeral<Included>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Included>(i => i).End(s => s.Value.Cents).Build();
        var handle = provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var key = StartIdempotencyKey.Create("order");
        var ct = TestContext.Current.CancellationToken;
        var first = await handle.StartOrGetAsync(new Included { Cents = 125 }, key, ct);
        Assert.Equal(125, await first.WaitForOutputAsync(ct));
        var different = await handle.StartOrGetAsync(new Included { Cents = 900 }, key, ct);
        Assert.Throws<WorkflowStartIdempotencyConflictException>(() => different.GetHandleOrThrow());
    }

    public sealed class Order { public int Cents; }
    public sealed class Included { [JsonInclude] public int Cents; }
}
