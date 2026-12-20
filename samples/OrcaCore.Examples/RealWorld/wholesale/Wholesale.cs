using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class Wholesale
{
    private sealed record Order(int Units, int UnitCents, int DiscountPercent = 0);

    public static async Task<string> RunAsync(CancellationToken token)
    {
        var pricing = Workflow.Ephemeral<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Order>(order => order)
            // Apply the new rate to every unit once the order reaches ten.
            .If(s => s.Value.Units >= 10, volume => volume.Then(context =>
            {
                context.ReplaceState(context.State with { DiscountPercent = 10 });
                return ValueTask.CompletedTask;
            }))
            .End(s => s.Value.Units * s.Value.UnitCents * (100 - s.Value.DiscountPercent) / 100)
            .Build();
        var regular = await RunLocal(pricing, new Order(9, 250), "cart-9", token);
        var discounted = await RunLocal(pricing, new Order(10, 250), "cart-10", token);
        return $"9 units {regular} cents, 10 units {discounted} cents";
    }
}
