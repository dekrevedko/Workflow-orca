using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task ManagementLegacyResizeAsync(Fixture first, Func<IServiceCollection> services, Type? providerType)
    {
        await ManagementLegacyScenarioAsync(first, services, "latest-unmarked");
        foreach (var scenario in new[] { "latest-marked", "same-pool", "other-pool", "non-resize", "mixed-null", "modern-null", "modern-malformed", "modern-saved" })
        {
            await using var f = new Fixture(services, first.Ct, Case.TerminationRetiresReadyAdmission, TimeSpan.FromHours(2));
            await f.InitializeAsync(providerType);
            await ManagementLegacyScenarioAsync(f, services, scenario);
        }
    }

    private static async Task ManagementLegacyScenarioAsync(Fixture f, Func<IServiceCollection> services, string scenario)
    {
        var x = ResourcePoolName.Create("X"); var y = ResourcePoolName.Create("Y");
        var holder = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var rival = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var original = new List<ResourcePoolTicket>();
        var split = scenario == "latest-marked";
        for (var ordinal = 0; ordinal < (split ? 2 : 1); ordinal++)
        {
            var acquired = await f.Pools.AcquireAsync(new(holder, "old-holder-" + ordinal,
                [new("Y", split ? 1 : 2)], f.Clock.Now, null), f.Ct);
            Assert.Equal(ResourcePoolAcquireStatus.Granted, acquired.Status); original.AddRange(acquired.Tickets);
            if (split && ordinal == 0) f.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.Equal(ResourcePoolAcquireStatus.Queued, (await f.Pools.AcquireAsync(new(rival, "old-rival", [new("Y", 1)], f.Clock.Now, null), f.Ct)).Status);
        var minimum = original.Min(t => t.ReviewDeadline); Assert.NotNull(minimum);
        using var old = new LegacyResizeWriter(f);
        if (split)
        {
            Assert.Equal(2, original.Select(t => t.ReviewDeadline).Distinct().Count());
            f.Clock.Advance(TimeSpan.FromHours(3)); await old.MarkAsync();
            Assert.All(await f.TicketsAsync(holder), t => Assert.True(t.ReviewMarked));
        }
        var observed = new ManagementGovernanceView(f.Governance);
        await using var warmRoot = ManagementRoot(f, services, f.EventStore, reusePools: false, queryGovernance: observed);
        var warm = warmRoot.GetRequiredService<IDurableResourcePoolManagement>();
        _ = await warm.GetAsync(y, f.Ct); // Actually initialized before A or any damage.
        var id = ResourcePoolOperationId.Create("legacy-A");
        var modern = scenario.StartsWith("modern-", StringComparison.Ordinal);
        var expectedA = new DurableResourcePoolResizeResult.Applied(id, y, 1, new(y, 1, 2, 1, 1, modern || split ? minimum : null));
        var applied = modern
            ? Assert.IsType<DurableResourcePoolResizeResult.Applied>(await warm.ResizeAsync(y, 1, id, f.Ct))
            : await old.ResizeAsync("Y", 1, id.Value);
        Assert.Equal(expectedA, applied);
        var initial = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var current = new DurableResourcePoolSnapshot(y, 1, 2, 1, 1, minimum);
        var unavailable = scenario is not ("latest-unmarked" or "latest-marked" or "modern-saved");
        if (scenario == "same-pool")
        {
            Assert.Equal(new DurableResourcePoolResizeResult.Applied(ResourcePoolOperationId.Create("legacy-B"), y, 3, new(y, 3, 2, 0, 1, null)),
                await old.ResizeAsync("Y", 3, "legacy-B"));
            current = current with { ConfiguredCapacity = 3, ResizeDebt = 0 };
        }
        else if (scenario == "other-pool")
            _ = await old.ResizeAsync("X", 1, "legacy-B"); // Equal capacity, global binding still changes.
        else if (scenario == "non-resize")
        {
            f.Clock.Advance(TimeSpan.FromHours(3)); await old.MarkAsync();
            Assert.All(await f.TicketsAsync(holder), t => Assert.True(t.ReviewMarked));
        }
        else if (scenario is "mixed-null" or "modern-saved")
        {
            var b = await warm.ResizeAsync(y, 3, ResourcePoolOperationId.Create("current-B"), f.Ct);
            current = new(y, 3, 3, 0, 0, minimum);
            Assert.Equal(new DurableResourcePoolResizeResult.Applied(ResourcePoolOperationId.Create("current-B"), y, 3, current), b);
            if (scenario == "mixed-null")
            {
                var head = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
                using var raw = JsonDocument.Parse(head.Record!.Payload);
                var a = raw.RootElement.GetProperty("State").GetProperty("ResizeOperations")[0];
                Assert.True(a.TryGetProperty("Snapshot", out var snapshot)); Assert.Equal(JsonValueKind.Null, snapshot.ValueKind);
            }
        }
        else if (scenario is "modern-null" or "modern-malformed")
        {
            var head = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var raw = JsonNode.Parse(head.Record!.Payload.Span)!; var a = raw["State"]!["ResizeOperations"]![0]!;
            if (scenario == "modern-null") a["Snapshot"] = null;
            else a["Snapshot"]!["ConfiguredCapacity"] = 17;
            Assert.IsType<ResourceGovernanceAppendResult.Committed>(await f.Governance.AppendAsync(f.Partition, head.Version,
                [ManagementRecord(head.Version + 1, JsonSerializer.SerializeToUtf8Bytes(raw))], f.Ct));
            TestContext.Current.TestOutputHelper!.WriteLine("R07 controlled modern receipt overlay: " + scenario);
        }
        var afterMutation = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        using (var before = JsonDocument.Parse(initial.Record!.Payload))
        using (var after = JsonDocument.Parse(afterMutation.Record!.Payload))
        {
            if (scenario is "same-pool" or "other-pool")
            {
                Assert.Equal(before.RootElement.GetProperty("State").GetProperty("Tickets").GetRawText(), after.RootElement.GetProperty("State").GetProperty("Tickets").GetRawText());
                Assert.Equal(before.RootElement.GetProperty("State").GetProperty("Waiters").GetRawText(), after.RootElement.GetProperty("State").GetProperty("Waiters").GetRawText());
            }
        }
        await using var coldRoot = ManagementRoot(f, services, f.EventStore, reusePools: false, queryGovernance: new ManagementGovernanceView(f.Governance));
        var coldView = (ManagementGovernanceView)coldRoot.GetRequiredService<IDurableResourceGovernanceStore>();
        var cold = coldRoot.GetRequiredService<IDurableResourcePoolManagement>();
        foreach (var (regime, api, view) in new[] { ("warm", warm, observed), ("cold", cold, coldView) })
        {
            var (result, error) = await ReadAsync(regime + "-A", view, () => api.ResizeAsync(y, 1, id, f.Ct).AsTask());
            if (scenario == "modern-malformed")
                Assert.True(error?.GetType() == typeof(InvalidOperationException) && error.Message == "A governance state contains malformed resource accounting.", "R07.MalformedResizeReceiptFailsVisibly:" + regime);
            else if (unavailable)
                Assert.True(error?.GetType() == typeof(InvalidOperationException) && error.Message == Unavailable(id), "R07.LegacyUnavailableResponse:" + scenario + ":" + regime);
            else Assert.True(error is null && expectedA.Equals(result), "R07.LegacyOriginalResponse:" + scenario + ":" + regime);
            if (scenario == "modern-malformed") continue;
            var (value, getError) = await ReadAsync(regime + "-Get", view, () => api.GetAsync(y, f.Ct).AsTask());
            Assert.True(getError is null && current.Equals(value), "R07.LegacyCurrentReadAvailable:" + scenario);
            var (listed, listError) = await ReadAsync(regime + "-List", view, () => api.ListAsync(f.Ct).AsTask());
            Assert.True(listError is null && new[] { new DurableResourcePoolSnapshot(x, 1, 0, 0, 0, null), current }
                .SequenceEqual(listed!.OrderBy(p => p.Name.Value)), "R07.LegacyCurrentListAvailable:" + scenario);
            foreach (var (pool, capacity) in new[] { (y, 2), (x, 1) })
            {
                var (conflict, conflictError) = await ReadAsync(regime + "-Conflict-" + pool.Value, view, () => api.ResizeAsync(pool, capacity, id, f.Ct).AsTask());
                Assert.True(conflictError is null && new DurableResourcePoolResizeResult.Conflict(id, y, 1, pool, capacity).Equals(conflict), "R07.LegacyKnownConflictAvailable:" + scenario);
            }
        }
        if (scenario != "modern-malformed" && unavailable)
        {
            var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var fresh = ResourcePoolOperationId.Create("current-fresh"); var target = current with { ConfiguredCapacity = 1, ResizeDebt = Math.Max(0, current.ReservedUnits - 1) };
            Assert.Equal(new DurableResourcePoolResizeResult.Applied(fresh, y, 1, target), await warm.ResizeAsync(y, 1, fresh, f.Ct));
            var committed = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); Assert.Equal(before.Version + 1, committed.Version);
            var (again, error) = await ReadAsync("warm-A-after-fresh", observed, () => warm.ResizeAsync(y, 1, id, f.Ct).AsTask());
            Assert.True(again is null && error?.GetType() == typeof(InvalidOperationException) && error.Message == Unavailable(id), "R07.LegacyUnavailableAfterFreshOperation:");
            Assert.Equal(new DurableResourcePoolResizeResult.Applied(fresh, y, 1, target), await warm.ResizeAsync(y, 1, fresh, f.Ct));
            ManagementSameHead(committed, await f.Governance.LoadLatestAsync(f.Partition, f.Ct));
            var (conflict, conflictError) = await ReadAsync("warm-Conflict-after-fresh", observed, () => warm.ResizeAsync(x, 1, id, f.Ct).AsTask());
            Assert.True(conflictError is null && new DurableResourcePoolResizeResult.Conflict(id, y, 1, x, 1).Equals(conflict), "R07.LegacyKnownConflictAfterFreshOperation:");
        }
        if (scenario != "modern-malformed")
        {
            var retained = await f.TicketsAsync(holder);
            Assert.Equal(original.OrderBy(t => t.TicketId), retained.Select(t => t with { ReviewMarked = false }).OrderBy(t => t.TicketId));
            Assert.All(retained, t => Assert.Equal(scenario is "latest-marked" or "non-resize", t.ReviewMarked));
        }
        Assert.Equal(0, f.OwnerCalls); Assert.Equal(0, f.RivalCalls); Assert.Empty(f.Physical);
        Assert.Empty(await f.EventStore.LoadTailAsync(new(holder), StreamVersion.Empty, f.Ct));
        Assert.Empty(await f.EventStore.LoadTailAsync(new(rival), StreamVersion.Empty, f.Ct));
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-legacy-scenario-complete", scenario,
            expectedA, current, unavailable, f.OwnerCalls, f.RivalCalls, original, head = LegacyHead(await f.Governance.LoadLatestAsync(f.Partition, f.Ct)) }));

        async Task<(T? Result, Exception? Error)> ReadAsync<T>(string label, ManagementGovernanceView view, Func<Task<T>> call)
        {
            var before = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var audit = await f.Governance.LoadAsync(f.Partition, f.Ct); var start = view.Heads.Count;
            var appends = view.AppendAttempts; var history = view.HistoryReads; T? result = default; Exception? error = null;
            try { result = await call(); } catch (Exception ex) { error = ex; }
            ManagementSameHead(before, await f.Governance.LoadLatestAsync(f.Partition, f.Ct));
            Assert.Equal(audit.Records.Select(row => (row.Sequence, row.FormatId, row.Checksum)),
                (await f.Governance.LoadAsync(f.Partition, f.Ct)).Records.Select(row => (row.Sequence, row.FormatId, row.Checksum)));
            Assert.Equal(appends, view.AppendAttempts); Assert.Equal(history, view.HistoryReads);
            var reads = view.Heads.Skip(start).ToArray(); Assert.NotEmpty(reads);
            Assert.All(reads, row =>
            {
                Assert.Equal(f.Partition, row.Requested); Assert.Equal(f.Partition, row.Returned); Assert.Equal(before.Version, row.Version);
                Assert.Equal(before.Record!.Sequence, row.Sequence); Assert.Equal(before.Record.FormatId, row.Format); Assert.Equal(before.Record.Checksum, row.Checksum);
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(before.Record.Payload.Span)), row.PayloadSha256);
            });
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-legacy-public-call", scenario, label,
                result = result is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(result, result.GetType()),
                errorType = error?.GetType().FullName, error?.Message, reads, appendDelta = view.AppendAttempts - appends,
                historyDelta = view.HistoryReads - history, head = LegacyHead(before) }));
            return (result, error);
        }
    }
    private static string Unavailable(ResourcePoolOperationId id) =>
        $"The original response for legacy resource pool resize operation '{id.Value}' is unavailable in the latest committed state.";
}
