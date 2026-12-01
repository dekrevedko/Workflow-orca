using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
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

    private static async Task ManagementLegacyResizeAsync(Fixture f, Func<IServiceCollection> services)
    {
        var y = ResourcePoolName.Create("Y");
        var held = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "legacy-holder",
            [new("Y", 2)], f.Clock.Now, null);
        var queued = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "legacy-waiter",
            [new("Y", 1)], f.Clock.Now, null);
        Assert.Equal(ResourcePoolAcquireStatus.Granted, (await f.Pools.AcquireAsync(held, f.Ct)).Status);
        Assert.Equal(ResourcePoolAcquireStatus.Queued, (await f.Pools.AcquireAsync(queued, f.Ct)).Status);
        var ticket = Assert.Single(await f.TicketsAsync(held.HolderInstanceId));
        Assert.False(ticket.ReviewMarked); Assert.True(ticket.ReviewDeadline > f.Clock.Now);
        var oldPath = Environment.GetEnvironmentVariable("ORCA_R07_OLD_RESIZE_HOSTING_PATH");
        LegacyResizeContext? context = null;
        object? oldManager = null; MethodInfo? resize = null;
        var violations = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(oldPath))
            {
                oldPath = Path.GetFullPath(oldPath);
                context = new(Path.GetDirectoryName(oldPath)!);
                var assembly = context.LoadFromAssemblyPath(oldPath);
                var optionsType = assembly.GetType("OrcaCore.Hosting.DurableResourcePoolOptions", true)!;
                var definitionType = assembly.GetType("OrcaCore.Hosting.DurableResourcePoolDefinition", true)!;
                var options = Activator.CreateInstance(optionsType)!;
                optionsType.GetProperty("PartitionId")!.SetValue(options, f.Partition);
                var definitions = Array.CreateInstance(definitionType, 2);
                definitions.SetValue(definitionType.GetMethod("Create")!.Invoke(null, [ResourcePoolName.Create("X"), 1, TimeSpan.FromHours(1)]), 0);
                definitions.SetValue(definitionType.GetMethod("Create")!.Invoke(null, [y, 2, TimeSpan.FromHours(2)]), 1);
                optionsType.GetProperty("Pools")!.SetValue(options, definitions);
                var type = assembly.GetType("OrcaCore.Hosting.ResourceLeases.DurableResourcePoolManagement", true)!;
                oldManager = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, [f.Governance, options], null)!;
                resize = type.GetMethod("ResizeAsync")!;
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
                {
                    phase = "R07-actual-old-resize-writer", assembly.Location,
                    sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
                    mvid = assembly.ManifestModule.ModuleVersionId, type = type.FullName,
                    isolatedAssemblies = context.Assemblies.Select(a => new { a.Location,
                        mvid = a.ManifestModule.ModuleVersionId,
                        sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(a.Location))) }),
                    publicContracts = new[] { typeof(DurableResourcePoolResizeResult), typeof(IDurableResourceGovernanceStore),
                        typeof(IDurableResourcePoolManagement) }.Select(t => new { type = t.FullName, t.Assembly.Location,
                            mvid = t.Assembly.ManifestModule.ModuleVersionId,
                            sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(t.Assembly.Location))) }),
                    fullOldDeploymentQualified = false
                }));
            }
            else TestContext.Current.TestOutputHelper!.WriteLine("R07-controlled-old-resize-overlay: no actual old-binary qualification.");

            var a = ResourcePoolOperationId.Create("legacy-A");
            var applied = await OldResizeAsync(y, 1, a);
            Assert.Equal(new DurableResourcePoolResizeResult.Applied(a, y, 1, new(y, 1, 2, 1, 1, null)), applied);
            await ObserveAsync("immediate", a, applied);
            var b = ResourcePoolOperationId.Create("legacy-B");
            _ = await OldResizeAsync(y, 3, b);
            await ObserveAsync("after-old-B", a, applied);
            Assert.Equal(0, f.OwnerCalls); Assert.Equal(0, f.RivalCalls); Assert.Empty(f.Physical);
            Assert.True(violations.Count == 0, "R07.LegacyReplayNeverInventsOriginal: " + string.Join("; ", violations));
        }
        finally { context?.Unload(); }

        async Task<DurableResourcePoolResizeResult.Applied> OldResizeAsync(ResourcePoolName pool, int capacity, ResourcePoolOperationId id)
        {
            DurableResourcePoolResizeResult result;
            if (oldManager is not null)
                result = await (ValueTask<DurableResourcePoolResizeResult>)resize!.Invoke(oldManager, [pool, capacity, id, f.Ct])!;
            else
            {
                // Ordinary runs exercise the explicitly controlled missing-response shape.
                await using var root = ManagementRoot(f, services, f.EventStore, reusePools: false);
                result = await root.GetRequiredService<IDurableResourcePoolManagement>().ResizeAsync(pool, capacity, id, f.Ct);
                var modern = Assert.IsType<DurableResourcePoolResizeResult.Applied>(result);
                var native = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
                var raw = JsonNode.Parse(native.Record!.Payload.Span)!;
                foreach (var binding in raw["State"]!["ResizeOperations"]!.AsArray()) binding!.AsObject().Remove("Snapshot");
                Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(f.Partition, native.Version,
                    [ManagementRecord(native.Version + 1, JsonSerializer.SerializeToUtf8Bytes(raw))], f.Ct));
                var tickets = (await f.Pools.ListPoolsAsync(f.Ct)).Single(p => p.Name == pool.Value).HeldTickets;
                result = modern with { Snapshot = modern.Snapshot with
                    { OldestReviewDeadline = tickets.Where(t => t.ReviewMarked).Select(t => t.ReviewDeadline).Where(t => t is not null).Min() } };
            }
            var head = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            using var json = JsonDocument.Parse(head.Record!.Payload);
            var operation = json.RootElement.GetProperty("State").GetProperty("ResizeOperations").EnumerateArray().Last();
            Assert.Equal(id.Value, operation.GetProperty("OperationId").GetString());
            Assert.False(operation.TryGetProperty("Snapshot", out _));
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-legacy-native-old-write", id,
                result = JsonSerializer.SerializeToElement(result, result.GetType()),
                head.PartitionId, head.Version, head.Record.Sequence, head.Record.FormatId, head.Record.Checksum,
                payload = Convert.ToBase64String(head.Record.Payload.Span) }));
            return Assert.IsType<DurableResourcePoolResizeResult.Applied>(result);
        }

        async Task ObserveAsync(string cut, ResourcePoolOperationId id, DurableResourcePoolResizeResult.Applied original)
        {
            var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var audit = await f.Governance.LoadAsync(f.Partition, f.Ct);
            var observed = new ManagementGovernanceView(f.Governance);
            await using var root = ManagementRoot(f, services, f.EventStore, reusePools: false, queryGovernance: observed);
            var manager = root.GetRequiredService<IDurableResourcePoolManagement>();
            DurableResourcePoolResizeResult? result = null; Exception? error = null;
            try { result = await manager.ResizeAsync(y, 1, id, f.Ct); } catch (Exception ex) { error = ex; }
            ManagementSameHead(before, await f.Governance.LoadLatestAsync(f.Partition, f.Ct));
            Assert.Equal(audit.Records.Select(r => (r.Sequence, r.FormatId, r.Checksum)),
                (await f.Governance.LoadAsync(f.Partition, f.Ct)).Records.Select(r => (r.Sequence, r.FormatId, r.Checksum)));
            Assert.NotEmpty(observed.Heads); Assert.Equal(0, observed.AppendAttempts); Assert.Equal(0, observed.HistoryReads);
            Assert.All(observed.Heads, row =>
            {
                Assert.Equal(f.Partition, row.Requested); Assert.Equal(f.Partition, row.Returned);
                Assert.Equal(before.Version, row.Version); Assert.Equal(before.Record!.Sequence, row.Sequence);
                Assert.Equal(before.Record.FormatId, row.Format); Assert.Equal(before.Record.Checksum, row.Checksum);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(before.Record.Payload.Span)), row.PayloadSha256);
            });
            var correct = error is null && original.Equals(result) || cut != "immediate" && error is InvalidOperationException;
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-legacy-replay-observation", cut,
                original, result = result is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(result, result.GetType()),
                error = error?.ToString(), correct, observations = observed.Heads,
                observed.AppendAttempts, observed.HistoryReads, before.PartitionId, before.Version,
                before.Record!.Checksum, payload = Convert.ToBase64String(before.Record.Payload.Span) }));
            if (!correct) violations.Add(cut);
        }
    }
}
