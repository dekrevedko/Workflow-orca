using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class Reconciliation
{
    private sealed record Till(int[] Sales, int[] Refunds, int Deposit, int Variance = 0);

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var close = Workflow.Durable<Till>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Till>(till => till)
            .Parallel<int>(totals => totals
                .Branch<int[]>(AuthoredBranchId.Create("sales"), s => s.Value.Sales, b => b.Return(s => s.Value.Sum()))
                .Branch<int[]>(AuthoredBranchId.Create("refunds"), s => s.Value.Refunds, b => b.Return(s => -s.Value.Sum())))
            // Refunds are already negative. A positive difference means cash is missing.
            .WhenAll((s, totals) => s.Value with { Variance = totals.Sum(t => t.Result) - s.Value.Deposit })
            .End(s => s.Value.Variance switch
            {
                0 => "balanced",
                > 0 => $"short by {s.Value.Variance} cents",
                _ => $"over by {-s.Value.Variance} cents"
            })
            .Build();
        var run = await Start(services, close, new Till([1200, 800], [150, 50], 1750), "register-1", ct);
        return await run.WaitForOutputAsync(ct);
    }, token);
}
