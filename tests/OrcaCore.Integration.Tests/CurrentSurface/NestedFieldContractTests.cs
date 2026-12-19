using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class NestedFieldContractTests
{
    public sealed class Cost { public int Cents; }
    public sealed class IncludedCost { [JsonInclude] public int Cents; }
    public class Envelope<T> where T : new()
    {
        [JsonInclude] private T cost = new();
        public T GetCost() => cost;
    }
    public sealed class Invoice : Envelope<Cost>;
    public sealed class IncludedInvoice : Envelope<IncludedCost>;
    public class PropertyEnvelope
    {
        [JsonInclude] private Cost Cost { get; set; } = new();
        public int GetCost() => Cost.Cents;
    }
    public sealed class PropertyInvoice : PropertyEnvelope;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue114_RejectOmittedNestedFieldsFromPrivateBaseMembers(bool property)
    {
        var id = DefinitionId.New();
        var v = DefinitionVersion.Initial;
        var diagnostics = property
            ? Workflow.Durable<int>(id, v).Init<PropertyInvoice>(x => x.GetCost()).End().TryBuild().Diagnostics
            : Workflow.Ephemeral<int>(id, v).Init<Invoice>(x => x.GetCost().Cents).End().TryBuild().Diagnostics;
        Assert.Contains(diagnostics, x => x.Code == "SFE-TYPE-002" && x.Message.Contains("Cents", StringComparison.Ordinal));
    }

    [Fact]
    public void Issue114_PrivateBaseFieldCannotCollapseEventIdentity()
    {
        var contract = WorkflowEventContract<Invoice>.Create(EventName.Create("invoice"), EventContractVersion.Initial);
        var route = new WorkflowEventRoute.Correlation(DefinitionId.New());
        var invoice = new Invoice();
        invoice.GetCost().Cents = 125;
        Assert.ThrowsAny<NotSupportedException>(() => WorkflowInboundEvent<Invoice>.Create(contract,
            EventId.Create("same"), CorrelationId.Create("order"), null, DateTimeOffset.UnixEpoch, route, invoice));
    }

    public class Root
    {
        public virtual Cost Extra { get; set; } = new();
    }

    public sealed class Leaf : Root
    {
        [JsonIgnore] public override Cost Extra { get; set; } = new();
        public int Cents { get; set; }
    }

    [Fact]
    public void Issue114_IgnoredOverrideDoesNotReviveItsBaseMember()
    {
        var result = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Leaf>(x => x.Cents).End().TryBuild();
        Assert.Empty(result.Diagnostics);
    }

    public class Totals
    {
        [JsonInclude] public int Cents;
    }

    public sealed class HiddenTotals : Totals
    {
        [JsonInclude] public new int Cents;
    }

    public sealed class AliasedTotals : Totals
    {
        [JsonInclude, JsonPropertyName("discounted")] public new int Cents;
    }

    public class Quoted
    {
        public int Cents { get; set; }
    }

    public sealed class Revised : Quoted
    {
        public new int Cents { get; set; }
    }

    [Fact]
    public void Issue114_NewPropertyIsNotAnOverride()
    {
        var result = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Revised>(x => x.Cents + ((Quoted)x).Cents).End().TryBuild();
        Assert.Contains(result.Diagnostics, x => x.Code == "SFE-TYPE-002" && x.Message.Contains("Cents", StringComparison.Ordinal));
    }

    public class Quote
    {
        public Cost Charge { get; set; } = new();
    }

    public sealed class RevisedQuote : Quote
    {
        [JsonPropertyName("discounted")] public new int Charge { get; set; }
    }

    [Fact]
    public void Issue114_AnAliasDoesNotBypassTheBaseContract()
    {
        var result = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<RevisedQuote>(x => x.Charge + ((Quote)x).Charge.Cents).End().TryBuild();
        Assert.Contains(result.Diagnostics, x => x.Code == "SFE-TYPE-002" && x.Message.Contains("Cents", StringComparison.Ordinal));
    }

    [Fact]
    public void Issue114_HiddenIncludedFieldsNeedDistinctWireNames()
    {
        var result = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<HiddenTotals>(x => x.Cents + ((Totals)x).Cents).End().TryBuild();
        Assert.Contains(result.Diagnostics, x => x.Code == "SFE-TYPE-002" && x.Message.Contains("Cents", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Issue114_AliasPreservesTwoIndependentFields()
    {
        using var stores = DurableTestHosts.CreateSharedInMemoryStores();
        using var provider = DurableTestHosts.BuildInMemory(stores);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<AliasedTotals>(x => x.Cents + ((Totals)x).Cents).End(s => s.Value).Build();
        var handle = provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var invoice = new AliasedTotals { Cents = 25 };
        ((Totals)invoice).Cents = 100;
        var key = StartIdempotencyKey.Create("discount");
        var ct = TestContext.Current.CancellationToken;
        var first = await handle.StartOrGetAsync(invoice, key, ct);
        Assert.Equal(125, await first.WaitForOutputAsync(ct));
        ((Totals)invoice).Cents = 200;
        var different = await handle.StartOrGetAsync(invoice, key, ct);
        Assert.Throws<WorkflowStartIdempotencyConflictException>(() => different.GetHandleOrThrow());
    }

    [Fact]
    public async Task Issue114_InheritedIncludedFieldPreservesStartIdentity()
    {
        var services = new ServiceCollection();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            TransientPools = []
        });
        using var provider = services.BuildServiceProvider();
        var flow = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<IncludedInvoice>(i => i.GetCost().Cents).End(s => s.Value).Build();
        var handle = provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var key = StartIdempotencyKey.Create("order");
        var ct = TestContext.Current.CancellationToken;
        var firstInvoice = new IncludedInvoice();
        firstInvoice.GetCost().Cents = 125;
        var other = new IncludedInvoice();
        other.GetCost().Cents = 900;
        var first = await handle.StartOrGetAsync(firstInvoice, key, ct);
        Assert.Equal(125, await first.WaitForOutputAsync(ct));
        var different = await handle.StartOrGetAsync(other, key, ct);
        Assert.Throws<WorkflowStartIdempotencyConflictException>(() => different.GetHandleOrThrow());
    }
}
