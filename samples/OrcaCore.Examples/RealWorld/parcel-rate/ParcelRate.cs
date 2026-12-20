using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class ParcelRate
{
    private sealed record Parcel(int Kilos, int Rate = 0);

    public static async Task<string> RunAsync(CancellationToken token)
    {
        var compare = Workflow.Ephemeral<Parcel>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(weight => new Parcel(weight))
            .Parallel<int>(rates => rates
                .Branch<int>(AuthoredBranchId.Create("courier"), s => s.Value.Kilos,
                    b => b.Return(kg => 200 + 90 * kg.Value))
                .Branch<int>(AuthoredBranchId.Create("postal"), s => s.Value.Kilos,
                    b => b.Return(kg => 450 + 30 * kg.Value)))
            // Both carriers quote the same parcel, so only the lower price matters.
            .WhenAll((parcel, rates) => parcel.Value with { Rate = rates.Min(r => r.Result) })
            .End(s => $"{s.Value.Kilos} kg for {s.Value.Rate} cents")
            .Build();
        return await RunLocal(compare, 6, "parcel-6", token);
    }
}
