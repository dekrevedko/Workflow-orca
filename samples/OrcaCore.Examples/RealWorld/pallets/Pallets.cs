using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class Pallets
{
    private sealed record Load(int Remaining, int Full);

    public static async Task<string> RunAsync(CancellationToken token)
    {
        var pack = Workflow.Ephemeral<Load>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(cases => new Load(cases, 0))
            // Stop with a partial pallet. Loose cases are counted separately.
            .While(s => s.Value.Remaining >= 24, body => body.Then(context =>
            {
                var load = context.State;
                context.ReplaceState(load with { Remaining = load.Remaining - 24, Full = load.Full + 1 });
                return ValueTask.CompletedTask;
            }))
            .End(s => $"{s.Value.Full} pallets, {s.Value.Remaining} loose cases")
            .Build();
        return await RunLocal(pack, 53, "load-53", token);
    }
}
