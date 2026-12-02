using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private sealed record ManagementGovernanceObservation(ResourceGovernancePartitionId Requested, ResourceGovernancePartitionId Returned,
        long Version, long? Sequence, string? Format, string? Checksum, string? PayloadSha256);
    private sealed class ManagementGovernanceView(IDurableResourceGovernanceStore inner) : IDurableResourceGovernanceStore
    {
        internal readonly List<ManagementGovernanceObservation> Heads = [];
        internal int HistoryReads, AppendAttempts;
        internal ResourceGovernancePartitionId? ReturnedPartition;
        public async ValueTask<ResourceGovernanceHead> LoadLatestAsync(ResourceGovernancePartitionId partition, CancellationToken ct = default)
        {
            var head = await inner.LoadLatestAsync(partition, ct);
            var result = ReturnedPartition is null ? head : ResourceGovernanceHead.Create(ReturnedPartition, head.Version, head.Record);
            Heads.Add(new(partition, result.PartitionId, result.Version, result.Record?.Sequence, result.Record?.FormatId, result.Record?.Checksum,
                result.Record is null ? null : Convert.ToHexStringLower(SHA256.HashData(result.Record.Payload.Span))));
            return result;
        }
        public ValueTask<ResourceGovernanceStream> LoadAsync(ResourceGovernancePartitionId partition, CancellationToken ct = default)
        { HistoryReads++; throw new InvalidOperationException("R07 query attempted governance history."); }
        public ValueTask<ResourceGovernanceAppendResult> AppendAsync(ResourceGovernancePartitionId partition, long expected,
            IReadOnlyList<ResourceGovernanceRecord> records, CancellationToken ct = default)
        { AppendAttempts++; return inner.AppendAsync(partition, expected, records, ct); }
    }

    private static ResourceGovernanceRecord ManagementRecord(long sequence, byte[] payload) => ResourceGovernanceRecord.FromPersisted(
        sequence, ResourceGovernanceRecord.V1Format, payload, Convert.ToHexStringLower(SHA256.HashData(payload)));

    private static void ManagementSameHead(ResourceGovernanceHead before, ResourceGovernanceHead after)
    {
        Assert.Equal(before.PartitionId, after.PartitionId); Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Record!.Sequence, after.Record!.Sequence); Assert.Equal(before.Record.FormatId, after.Record.FormatId);
        Assert.Equal(before.Record.Checksum, after.Record.Checksum); Assert.Equal(before.Record.Payload.ToArray(), after.Record.Payload.ToArray());
    }

    private static async Task ManagementLatestHeadAsync(Fixture f, ServiceProvider reader, Func<IServiceCollection> services)
    {
        var y = ResourcePoolName.Create("Y"); var a = ResourcePoolOperationId.Create("latest-A-" + f.Partition.Value);
        var manager = reader.GetRequiredService<IDurableResourcePoolManagement>();
        var expectedA = new DurableResourcePoolResizeResult.Applied(a, y, 1,
            new(y, 1, 2, 1, 1, f.Original.Single(row => row.PoolName == "Y").ReviewDeadline));
        Assert.Equal(expectedA, await manager.ResizeAsync(y, 1, a, f.Ct));
        var b = ResourcePoolOperationId.Create("latest-B-" + f.Partition.Value);
        var currentY = new DurableResourcePoolSnapshot(y, 3, 2, 0, 1, f.Original.Single(row => row.PoolName == "Y").ReviewDeadline);
        Assert.Equal(new DurableResourcePoolResizeResult.Applied(b, y, 3, currentY), await manager.ResizeAsync(y, 3, b, f.Ct));
        var expected = new[] { new DurableResourcePoolSnapshot(ResourcePoolName.Create("X"), 1, 1, 0, 1,
            f.Original.Single(row => row.PoolName == "X").ReviewDeadline), currentY };
        var seed = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); var valid = seed.Record!.Payload.ToArray();
        var badOld = ManagementRecord(seed.Version + 1, "{\"Kind\":\"unreadable-old-business\"}"u8.ToArray());
        var copied = ManagementRecord(seed.Version + 2, valid);
        Assert.Equal(seed.Version + 2, Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(
            f.Partition, seed.Version, [badOld, copied], f.Ct)).Version);
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-latest-native-suffix", partition = f.Partition,
            records = new[] { seed.Record, badOld, copied }.Select(row => new { row.Sequence, row.FormatId, row.Checksum, payload = Convert.ToBase64String(row.Payload.Span) }) }));
        var audit = await f.Governance.LoadAsync(f.Partition, f.Ct);
        Assert.Equal(seed.Version + 2, audit.Version); Assert.Equal(badOld.Checksum, audit.Records[^2].Checksum);
        Assert.Equal(badOld.Payload.ToArray(), audit.Records[^2].Payload.ToArray()); Assert.Equal(valid, audit.Records[^1].Payload.ToArray());
        Assert.Equal(badOld.FormatId, audit.Records[^2].FormatId); Assert.Equal(copied.FormatId, audit.Records[^1].FormatId);
        Assert.Equal(copied.Checksum, audit.Records[^1].Checksum);
        Assert.Equal(Enumerable.Range(1, checked((int)audit.Version)).Select(value => (long)value), audit.Records.Select(row => row.Sequence));
        var view = new ManagementGovernanceView(f.Governance);
        await using var cold = ManagementRoot(f, services, f.EventStore, reusePools: false, queryGovernance: view);
        var current = cold.GetRequiredService<IDurableResourcePoolManagement>();
        var w = await f.CheckpointAsync(); var history = await f.HistoryAsync();
        var detached = await ValidAsync("List", () => current.ListAsync(f.Ct).AsTask());
        Assert.Equal(expected, detached.OrderBy(row => row.Name.Value).ToArray());
        var frozen = JsonSerializer.Serialize(detached);
        Assert.Equal(currentY, await ValidAsync("Get", () => current.GetAsync(y, f.Ct).AsTask()));
        Assert.Equal(expectedA, await ValidAsync("ReplayA", () => current.ResizeAsync(y, 1, a, f.Ct).AsTask()));
        Assert.Equal(new DurableResourcePoolResizeResult.Conflict(a, y, 1, y, 2),
            await ValidAsync("ConflictA", () => current.ResizeAsync(y, 2, a, f.Ct).AsTask()));
        Assert.Equal(expected, (await ValidAsync("WarmList", () => current.ListAsync(f.Ct).AsTask())).OrderBy(row => row.Name.Value).ToArray());
        Assert.Equal(frozen, JsonSerializer.Serialize(detached));
        Assert.Equal(w.StreamVersion, (await f.CheckpointAsync()).StreamVersion); Assert.Equal(w.Payload, (await f.CheckpointAsync()).Payload);
        Assert.Equal(history.Select(row => row.EventId), (await f.HistoryAsync()).Select(row => row.EventId));

        foreach (var shape in new[] { "unknown-kind", "duplicate-pool", "missing-history-field", "empty-pools", "zero-ticket-units" })
        {
            var raw = JsonNode.Parse(valid)!.AsObject(); var state = raw["State"]!.AsObject();
            switch (shape)
            {
                case "unknown-kind": raw["Kind"] = "unknown-r07"; break;
                case "duplicate-pool": state["Pools"]!.AsArray().Add(state["Pools"]![0]!.DeepClone()); break;
                case "missing-history-field": state.Remove("ExpiredTickets"); break;
                case "empty-pools": state["Pools"]!.AsArray().Clear(); break;
                case "zero-ticket-units": state["Tickets"]![0]!["Units"] = 0; break;
            }
            await AppendAsync(JsonSerializer.SerializeToUtf8Bytes(raw));
            var damaged = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var expectedError = shape switch
            {
                "unknown-kind" => "Unknown durable resource-governance record 'unknown-r07'.",
                "duplicate-pool" => "A governance state contains an invalid or duplicate pool.",
                "missing-history-field" => $"Unreadable resource governance record for partition '{f.Partition}' at version {damaged.Version}.",
                "empty-pools" => "Malformed lease ownership proof.",
                _ => "A governance state contains malformed resource accounting."
            };
            await InvalidAsync(shape, expectedError, shape == "missing-history-field");
            await AppendAsync(valid);
            Assert.Equal(expected, (await ValidAsync("WarmRestored-" + shape, () => current.ListAsync(f.Ct).AsTask())).OrderBy(row => row.Name.Value).ToArray());
        }
        await InvalidAsync("wrong-returned-partition", null, false, ResourceGovernancePartitionId.Create("foreign-" + f.Partition.Value));
        await using var fresh = ManagementRoot(f, services, f.EventStore, reusePools: false);
        Assert.Equal(expected, (await fresh.GetRequiredService<IDurableResourcePoolManagement>().ListAsync(f.Ct)).OrderBy(row => row.Name.Value).ToArray());
        Assert.Equal(frozen, JsonSerializer.Serialize(detached)); Assert.Equal(0, f.OwnerCalls); Assert.Empty(f.Physical);
        await f.ObserveAsync("R07-latest-head-complete");

        async Task<T> ValidAsync<T>(string label, Func<Task<T>> call)
        {
            var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); var reads = view.Heads.Count;
            T result = default!; Exception? error = null; try { result = await call(); } catch (Exception ex) { error = ex; }
            ManagementSameHead(before, await f.Governance.LoadLatestAsync(f.Partition, f.Ct));
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-valid-latest-public-call", label,
                before.Version, result = result is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(result, result.GetType()),
                error = error?.ToString(), observations = view.Heads.Skip(reads), view.HistoryReads, view.AppendAttempts }));
            Assert.True(error is null, "R07.ValidLatestReadDoesNotReplayHistory:" + label + " " + error);
            Assert.Equal(0, view.HistoryReads); Assert.Equal(0, view.AppendAttempts); AssertObserved(view, reads, before);
            return result;
        }
        async Task AppendAsync(byte[] payload)
        {
            var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            Assert.Equal(before.Version + 1, Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(
                f.Partition, before.Version, [ManagementRecord(before.Version + 1, payload)], f.Ct)).Version);
        }
        void AssertObserved(ManagementGovernanceView observed, int start, ResourceGovernanceHead native, ResourceGovernancePartitionId? returned = null)
        {
            var reads = observed.Heads.Skip(start).ToArray(); Assert.True(reads.Length > 0, "R07.PublicManagementObservesCurrentHead:");
            Assert.All(reads, row =>
            {
                Assert.Equal(f.Partition, row.Requested); Assert.Equal(returned ?? f.Partition, row.Returned);
                Assert.Equal(native.Version, row.Version); Assert.Equal(native.Record!.Sequence, row.Sequence);
                Assert.Equal(native.Record.FormatId, row.Format); Assert.Equal(native.Record.Checksum, row.Checksum);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(native.Record.Payload.Span)), row.PayloadSha256);
            });
        }
        async Task InvalidAsync(string shape, string? expectedError, bool jsonCause, ResourceGovernancePartitionId? returned = null)
        {
            var nativeVariant = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-latest-native-variant", shape,
                nativeVariant.PartitionId, nativeVariant.Version, nativeVariant.Record!.Sequence, nativeVariant.Record.FormatId, nativeVariant.Record.Checksum,
                payload = Convert.ToBase64String(nativeVariant.Record.Payload.Span) }));
            var invalidView = new ManagementGovernanceView(f.Governance) { ReturnedPartition = returned };
            await using var root = ManagementRoot(f, services, f.EventStore, reusePools: false, queryGovernance: invalidView);
            try
            {
                view.ReturnedPartition = returned;
                await CheckAsync("cold", root.GetRequiredService<IDurableResourcePoolManagement>(), invalidView);
                await CheckAsync("warm", current, view);
            }
            finally { view.ReturnedPartition = null; }
            async Task CheckAsync(string regime, IDurableResourcePoolManagement api, ManagementGovernanceView observed)
            {
                foreach (var method in new[] { "List", "Get", "Resize" })
                {
                    var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); var start = observed.Heads.Count; Exception? error = null;
                    try
                    {
                        if (method == "List") _ = await api.ListAsync(f.Ct);
                        else if (method == "Get") _ = await api.GetAsync(y, f.Ct);
                        else _ = await api.ResizeAsync(y, 3, ResourcePoolOperationId.Create("invalid-" + shape), f.Ct);
                    }
                    catch (Exception ex) { error = ex; }
                    ManagementSameHead(before, await f.Governance.LoadLatestAsync(f.Partition, f.Ct));
                    // Exact spelling/order is an implementation witness, not the integrity contract.
                    var witness = expectedError ?? $"Governance store returned partition '{returned}' for '{f.Partition}'.";
                    TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-invalid-latest-public-call", shape, regime, method,
                        before.Version, errorType = error?.GetType().FullName, error?.Message, cause = error?.InnerException?.GetType().FullName,
                        diagnosticWitness = witness, witnessMatched = error?.Message == witness,
                        observations = observed.Heads.Skip(start), observed.HistoryReads, observed.AppendAttempts,
                        record = new { before.PartitionId, before.Record!.Sequence, before.Record.FormatId, before.Record.Checksum } }));
                    Assert.True(error is InvalidOperationException && !string.IsNullOrWhiteSpace(error.Message), "R07.InvalidLatestFailsVisibly:" + shape + ":" + method);
                    if (jsonCause) Assert.IsType<JsonException>(error!.InnerException);
                    AssertObserved(observed, start, before, returned);
                    Assert.Equal(0, observed.HistoryReads); Assert.Equal(0, observed.AppendAttempts);
                }
            }
        }
    }
}
