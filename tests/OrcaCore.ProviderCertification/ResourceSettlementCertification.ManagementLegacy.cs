using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private sealed class LegacyResizeContext(string directory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name) =>
            name.Name is "OrcaCore.Durable.Hosting" or "OrcaCore.Engine.Durable"
                ? LoadFromAssemblyPath(Path.Combine(directory, name.Name + ".dll"))
                : Default.Assemblies.FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name));
    }

    private sealed class LegacyResizeWriter : IDisposable
    {
        private readonly Fixture f;
        private readonly LegacyResizeContext? context;
        private readonly object? manager;
        private readonly MethodInfo? resize;
        private readonly IResourcePoolStore? pools;
        internal LegacyResizeWriter(Fixture f)
        {
            this.f = f;
            var path = Environment.GetEnvironmentVariable("ORCA_R07_OLD_RESIZE_HOSTING_PATH");
            if (string.IsNullOrWhiteSpace(path))
            {
                TestContext.Current.TestOutputHelper!.WriteLine("R07-controlled-old-resize-overlay: no actual old-binary qualification.");
                return;
            }
            path = Path.GetFullPath(path); context = new(Path.GetDirectoryName(path)!);
            var assembly = context.LoadFromAssemblyPath(path);
            var optionsType = assembly.GetType("OrcaCore.Hosting.DurableResourcePoolOptions", true)!;
            var definitionType = assembly.GetType("OrcaCore.Hosting.DurableResourcePoolDefinition", true)!;
            var options = Activator.CreateInstance(optionsType)!;
            optionsType.GetProperty("PartitionId")!.SetValue(options, f.Partition);
            var definitions = Array.CreateInstance(definitionType, 2);
            foreach (var (name, capacity, review, index) in new[] { ("X", 1, 1, 0), ("Y", 2, 2, 1) })
                definitions.SetValue(definitionType.GetMethod("Create")!.Invoke(null,
                    [ResourcePoolName.Create(name), capacity, TimeSpan.FromHours(review)]), index);
            optionsType.GetProperty("Pools")!.SetValue(options, definitions);
            var type = assembly.GetType("OrcaCore.Hosting.ResourceLeases.DurableResourcePoolManagement", true)!;
            manager = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, [f.Governance, options], null)!;
            resize = type.GetMethod("ResizeAsync")!;
            pools = (IResourcePoolStore)type.GetField("aggregate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
            var identities = context.Assemblies.Select(a => new { a.Location, mvid = a.ManifestModule.ModuleVersionId.ToString(),
                sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(a.Location))) }).ToArray();
            var receiptPath = Environment.GetEnvironmentVariable("ORCA_R07_PROBES_BUILD_RECEIPT");
            if (!string.IsNullOrWhiteSpace(receiptPath))
            {
                using var receipt = JsonDocument.Parse(File.ReadAllBytes(receiptPath));
                var historical = receipt.RootElement.GetProperty("historical").GetProperty("resize");
                Assert.Equal("c869b408429773b4b6ecf8d1d3273a2ac5115b75", historical.GetProperty("revision").GetString());
                var expected = historical.GetProperty("assemblies").EnumerateArray().ToArray();
                Assert.Equal(2, identities.Length); Assert.Equal(2, expected.Length);
                foreach (var actual in identities)
                {
                    var match = expected.Single(a => Path.GetFullPath(a.GetProperty("path").GetString()!) == Path.GetFullPath(actual.Location));
                    Assert.Equal(match.GetProperty("sha256").GetString(), actual.sha256);
                    Assert.Equal(match.GetProperty("mvid").GetString(), actual.mvid);
                }
            }
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-actual-old-resize-writer",
                assembly.Location, sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
                mvid = assembly.ManifestModule.ModuleVersionId, isolatedAssemblies = identities,
                sharedContracts = new[] { typeof(DurableResourcePoolResizeResult), typeof(IDurableResourceGovernanceStore), typeof(IDurableResourcePoolManagement) }
                    .Select(t => new { type = t.FullName, t.Assembly.Location, mvid = t.Assembly.ManifestModule.ModuleVersionId,
                        sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(t.Assembly.Location))) }), receiptPath,
                fullOldDeploymentQualified = false }));
        }

        internal async Task<DurableResourcePoolResizeResult.Applied> ResizeAsync(string pool, int capacity, string id)
        {
            DurableResourcePoolResizeResult result;
            if (manager is not null)
                result = await (ValueTask<DurableResourcePoolResizeResult>)resize!.Invoke(manager,
                    [ResourcePoolName.Create(pool), capacity, ResourcePoolOperationId.Create(id), f.Ct])!;
            else
            {
                var head = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
                var raw = JsonNode.Parse(head.Record!.Payload.Span)!; var state = raw["State"]!;
                state["Pools"]!.AsArray().Single(p => p!["Name"]!.GetValue<string>() == pool)!["CurrentCapacity"] = capacity;
                state["ResizeOperations"]!.AsArray().Add(new JsonObject { ["OperationId"] = id, ["PoolName"] = pool, ["Capacity"] = capacity });
                raw["Operation"] = "pool-resized";
                await PublishOverlayAsync(raw, head);
                var held = state["Tickets"]!.AsArray().Where(t => t!["PoolName"]!.GetValue<string>() == pool).ToArray();
                var reserved = held.Sum(t => t!["Units"]!.GetValue<int>());
                var deadline = held.Where(t => t!["ReviewMarked"]!.GetValue<bool>())
                    .Select(t => t!["ReviewDeadline"]?.GetValue<DateTimeOffset>()).Where(t => t is not null).Min();
                result = new DurableResourcePoolResizeResult.Applied(ResourcePoolOperationId.Create(id), ResourcePoolName.Create(pool), capacity,
                    new(ResourcePoolName.Create(pool), capacity, reserved, Math.Max(0, reserved - capacity),
                        state["Waiters"]!.AsArray().Count(w => w!["Requirements"]!.AsArray().Any(q => q!["PoolName"]!.GetValue<string>() == pool)), deadline));
            }
            var native = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            using var json = JsonDocument.Parse(native.Record!.Payload);
            var binding = json.RootElement.GetProperty("State").GetProperty("ResizeOperations").EnumerateArray().Last();
            Assert.Equal(id, binding.GetProperty("OperationId").GetString()); Assert.False(binding.TryGetProperty("Snapshot", out _));
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-legacy-native-old-write", id,
                result = JsonSerializer.SerializeToElement(result, result.GetType()), head = LegacyHead(native) }));
            return Assert.IsType<DurableResourcePoolResizeResult.Applied>(result);
        }

        internal async Task MarkAsync()
        {
            await (pools ?? f.Pools).ExpireTicketsAsync(f.Clock.Now, f.Ct);
            if (pools is null)
            {
                var head = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
                await PublishOverlayAsync(JsonNode.Parse(head.Record!.Payload.Span)!, head);
            }
            var native = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            using var json = JsonDocument.Parse(native.Record!.Payload);
            Assert.Equal("tickets-review-marked", json.RootElement.GetProperty("Operation").GetString());
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-legacy-native-old-mark", head = LegacyHead(native) }));
        }

        private async Task PublishOverlayAsync(JsonNode raw, ResourceGovernanceHead head)
        {
            foreach (var operation in raw["State"]!["ResizeOperations"]!.AsArray()) operation!.AsObject().Remove("Snapshot");
            Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(f.Partition, head.Version,
                [ManagementRecord(head.Version + 1, JsonSerializer.SerializeToUtf8Bytes(raw))], f.Ct));
        }
        public void Dispose() => context?.Unload();
    }

    private static object LegacyHead(ResourceGovernanceHead head) => new { head.PartitionId, head.Version, head.Record!.Sequence,
        head.Record.FormatId, head.Record.Checksum, payload = Convert.ToBase64String(head.Record.Payload.Span) };
}
