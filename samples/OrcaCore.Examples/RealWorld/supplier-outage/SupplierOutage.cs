using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class SupplierOutage
{
    private sealed record Supply(int Requested, int Confirmed = 0, int Offline = 0);

    public static async Task<string> RunAsync(CancellationToken token)
    {
        var source = Workflow.Ephemeral<Supply>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(quantity => new Supply(quantity))
            .Parallel<int>(suppliers => suppliers
                .Branch<int>(AuthoredBranchId.Create("local"), s => s.Value.Requested,
                    b => b.Return(q => Math.Min(7, q.Value)))
                .Branch<int>(AuthoredBranchId.Create("remote"), s => s.Value.Requested,
                    b => b.Then(_ => ValueTask.FromException(new IOException("Supplier offline"))).Return(q => q.Value)))
            // Keep the local allocation even if another supplier is unavailable.
            .WhenAllOutcomes((s, results) => s.Value with
            {
                Confirmed = results.OfType<BranchOutcome<int>.Succeeded>().Sum(r => r.Result),
                Offline = results.Count(r => r is BranchOutcome<int>.Failed)
            })
            .End(s => $"{s.Value.Confirmed} confirmed, {s.Value.Requested - s.Value.Confirmed} backordered, {s.Value.Offline} offline")
            .Build();
        return await RunLocal(source, 12, "parts-12", token);
    }
}
