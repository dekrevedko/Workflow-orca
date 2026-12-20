using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrcaCore.Core.Authoring;
using OrcaCore.Core.Building;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using Xunit;

namespace OrcaCore.Core.Tests.Compilation;

[Trait("AC", "AC-654")]
public sealed class WorkflowContractManifestTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SamePlanAndTypeInventory_CannotSwapRoles(bool durable)
    {
        var id = DefinitionId.New();
        var first = durable
            ? new DurableWorkflowBuilder<int>(id, DefinitionVersion.Initial).Init<string>(_ => 1).End().Build()
            : new EphemeralWorkflowBuilder<int>(id, DefinitionVersion.Initial).Init<string>(_ => 1).End().Build();
        var second = durable
            ? new DurableWorkflowBuilder<string>(id, DefinitionVersion.Initial).Init<int>(_ => "one").End().Build()
            : new EphemeralWorkflowBuilder<string>(id, DefinitionVersion.Initial).Init<int>(_ => "one").End().Build();

        Assert.Equal(first.CompiledPlan.Fingerprint, second.CompiledPlan.Fingerprint);
        Assert.Equal("root/input", first.Contracts.FirstDifference(second.Contracts));
        Assert.NotEqual(first.Contracts.Digest, second.Contracts.Digest);
        Assert.Same(first.Contracts, first.CompiledPlan.Contracts);
        Assert.Null(first.Contracts.FirstDifference(first.Contracts.Canonical));
        Assert.Equal("format", first.Contracts.FirstDifference("{"));
    }

    [Fact]
    public void GoldenManifest_PinsRoleOrderCodecProofAndAbsence()
    {
        var binding = new DurableWorkflowBuilder<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v => v).End().Build().Contracts;
        const string int32 = """{"format":1,"codec":"orcacore-json-v1","type":{"kind":"int32","nullable":false}}""";
        var proof = "orcacore-resume-payload-v1:" + Hash(typeof(int).AssemblyQualifiedName!);
        var expected = """{"format":1,"codec":"orcacore-json-v1","mode":"durable","values":[""" +
            $$"""{"path":"root/input","nominal":"{{proof}}","schema":{{int32}}},""" +
            $$"""{"path":"root/state","nominal":"{{proof}}","schema":{{int32}}},""" +
            """{"path":"root/output","nominal":null,"schema":null}],"events":[],"subscriptions":[]}""";
        Assert.Equal(expected, binding.Canonical);
        Assert.Equal(Hash(expected), binding.Digest);
    }

    [Fact]
    public void WireShapesIgnoreClrNames_ButStaticWaitBindingsPinThem()
    {
        var left = ContractProbe.Compile<Order>();
        var right = ContractProbe.Compile<OrderAlias>();
        var renamed = ContractProbe.Compile<ChangedWireName>();
        var a = Assert.Single(left.Events);
        var b = Assert.Single(right.Events);

        Assert.Equal(a.Schema, b.Schema);
        Assert.Equal(a.Digest, b.Digest);
        Assert.DoesNotContain(nameof(Order), a.Schema);
        Assert.NotEqual(a.Schema, Assert.Single(renamed.Events).Schema);
        Assert.Equal("root/1/wait", left.FirstDifference(right));
        Assert.Equal("root/1/wait", left.FirstDifference(renamed.Canonical));
        Assert.Equal("root/1/wait", left.FirstDifference(right.Canonical));
    }

    [Fact]
    public void BranchAndItemOnlyValues_ArePinnedWithSeparateSignalAndPublicationRoles()
    {
        var signal = WorkflowEventContract.Create(EventName.Create("ready"), EventContractVersion.Initial);
        var root = new DurableWorkflowBuilder<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x)
            .Parallel<long>(scope => scope.Branch("a/b", _ => new Order(1), branch =>
            {
                branch.AddPublish(signal, _ => CorrelationId.Create("key"));
                branch.Return(_ => 1L);
            }), (parent, _) => parent.Value);
        root.AddForEach<decimal, string, bool>(_ => [1m], WorkflowPartitioner<decimal>.Items(),
            _ => "active", item =>
            {
                item.AddWait(signal, _ => CorrelationId.Create("key"), WorkflowWaitMode.Cold);
                item.Return(_ => true);
            }, ForEachJoinPolicy.WhenAll, ForEachFailurePolicy.FailFast, 1, null);
        var manifest = root.AddTypedEnd(v => v).Build().Contracts;
        var roles = manifest.Values.ToDictionary(b => b.Path, b => b.Type);
        Assert.Equal(typeof(Order), roles["root/1/branches/a~1b/state"]);
        Assert.Equal(typeof(long), roles["root/1/branches/a~1b/1/return"]);
        Assert.Equal(typeof(decimal), roles["root/2/item"]);
        Assert.Equal(typeof(string), roles["root/2/item-state"]);
        Assert.Equal(typeof(bool), roles["root/2/result"]);
        Assert.Equal(typeof(int), roles["root/output"]);
        var writer = Assert.Single(manifest.Events, e => e.IsWriter);
        var waiter = Assert.Single(manifest.Events, e => !e.IsWriter);
        Assert.False(writer.SignalOnly);
        Assert.Null(writer.PayloadType);
        Assert.True(waiter.SignalOnly);
        Assert.Equal("root/1/branches/a~1b/0/publish", writer.Path);
        Assert.Equal("root/2/item/0/wait", waiter.Path);
        Assert.Equal("""{"format":1,"codec":"orcacore-json-v1","type":null}""", writer.Schema);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-656")]
    public void StaticEventBindings_IncludeUntakenConditionalBranches(bool durable)
    {
        var descriptor = WorkflowEventContract<Order>.Create(EventName.Create("invoice.paid"), EventContractVersion.Initial);
        void Author(BranchScopeBuilder<int, int> scope) => scope.Branch("billing", parent => parent.Value, branch =>
        {
            branch.AddIf(_ => false, then =>
            {
                if (durable)
                    PublicBranchPublishAuthoring.Add(then, descriptor,
                        _ => CorrelationId.Create("invoice"), _ => new Order(1));
                else
                    then.AddWait(descriptor, _ => CorrelationId.Create("invoice"), WorkflowWaitMode.Resident);
            }, otherwise: null);
            branch.Return(value => value.Value);
        });
        var manifest = durable
            ? new DurableWorkflowBuilder<int>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<int>(v => v).Parallel<int>(Author, (parent, _) => parent.Value).End().Build().Contracts
            : new EphemeralWorkflowBuilder<int>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<int>(v => v).Parallel<int>(Author, (parent, _) => parent.Value).End().Build().Contracts;
        var nested = Assert.Single(manifest.Events);
        Assert.Equal(durable, nested.IsWriter);
        Assert.Equal("root/1/branches/billing/0/then/0/" + (durable ? "publish" : "wait"), nested.Path);
        Assert.Equal(typeof(Order), nested.PayloadType);
        var reader = Assert.Single(ContractProbe.Compile<Order>().Events);
        Assert.Equal((reader.Name, reader.Version, reader.Schema), (nested.Name, nested.Version, nested.Schema));
        Assert.NotEqual(nested.Digest, Assert.Single(ContractProbe.Compile<ChangedWireName>().Events).Digest);
    }

    [Fact]
    public void IdenticalProofAndDigestInSeparateContexts_DoNotAuthorizeALocalTypeSubstitution()
    {
        var context = new AssemblyLoadContext("same-identity", isCollectible: true);
        try
        {
            var assembly = context.LoadFromAssemblyPath(typeof(Order).Assembly.Location);
            var alias = assembly.GetType(typeof(Order).FullName!, throwOnError: true)!;
            Assert.NotEqual(typeof(Order), alias);
            var actual = ContractProbe.Compile<Order>();
            var sameProof = new WorkflowContractManifest(WorkflowExecutionMode.Durable, actual.Values,
                [Assert.Single(actual.Events) with { PayloadType = alias }]);
            Assert.Equal(actual.Digest, sameProof.Digest);
            Assert.Equal(actual.Canonical, sameProof.Canonical);
            Assert.Equal("root/1/wait", actual.FirstDifference(sameProof));
        }
        finally { context.Unload(); }
    }

    [Fact]
    public void MetadataContextAndReflection_AgreeWithoutSharingASealedRegistry()
    {
        var reflection = ContractProbe.Compile<Batch>().Canonical;
        // Load the actual product and this test assembly again, isolating the process-wide
        // registry without a reset hook or an order dependency on the rest of the test run.
        var context = new AssemblyLoadContext("generated-contract", isCollectible: true);
        try
        {
            context.LoadFromAssemblyPath(typeof(WorkflowJsonMetadata).Assembly.Location);
            context.LoadFromAssemblyPath(typeof(WorkflowContractManifest).Assembly.Location);
            var assembly = context.LoadFromAssemblyPath(typeof(ContractProbe).Assembly.Location);
            var probe = assembly.GetType(typeof(ContractProbe).FullName!, throwOnError: true)!;
            var generated = (string)probe.GetMethod(nameof(ContractProbe.Generated))!.Invoke(null, null)!;
            Assert.Equal(reflection, generated);
        }
        finally { context.Unload(); }
    }

    [Fact]
    public void ShapeCapturesEnumsOrderingDiscriminatorsAndNullability()
    {
        var wire = Assert.Single(ContractProbe.Compile<Batch>().Events).Schema;
        using var document = JsonDocument.Parse(wire);
        var members = document.RootElement.GetProperty("type").GetProperty("members");
        Assert.Equal("category", members[0].GetProperty("name").GetString());
        Assert.Equal("-1", members[0].GetProperty("type").GetProperty("values").GetProperty("Closed").GetString());
        Assert.True(members[1].GetProperty("required").GetBoolean());
        Assert.True(members[1].GetProperty("type").GetProperty("element").GetProperty("nullable").GetBoolean());
        Assert.Contains("\"tag\":\"s:invoice\"", wire);
        Assert.Contains("\"kind\":\"map\"", wire);
        Assert.DoesNotContain(typeof(Batch).FullName!, wire);
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

internal static class ContractProbe
{
    internal static WorkflowContractManifest Compile<T>() =>
        new DurableWorkflowBuilder<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v => v)
            .Wait(WorkflowEventContract<T>.Create(EventName.Create("invoice.paid"), EventContractVersion.Initial),
                _ => CorrelationId.Create("invoice")).End().Build().Contracts;

    public static string Generated()
    {
        WorkflowJsonMetadata.Register<ContractMetadata>();
        return Compile<Batch>().Canonical;
    }
}

internal sealed record Order([property: JsonPropertyName("id")] int Number);
internal sealed record OrderAlias([property: JsonPropertyName("id")] int Id);
internal sealed record ChangedWireName([property: JsonPropertyName("key")] int Number);
internal enum BatchCategory : short { Open = 0, Closed = -1 }
[JsonDerivedType(typeof(InvoiceItem), "invoice")]
internal abstract record BatchItem;
internal sealed record InvoiceItem(int Value) : BatchItem;
internal sealed class Batch
{
    public required List<int?> Amounts { get; set; }
    [JsonPropertyName("category"), JsonPropertyOrder(-1)]
    public BatchCategory Category { get; set; }
    public Dictionary<string, BatchItem> Items { get; set; } = [];
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Batch))]
internal partial class ContractMetadata : JsonSerializerContext;
