using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class Checkout
{
    public sealed record Cart(int Units, int UnitCents);

    public static EphemeralWorkflowDefinition<Cart, int> Total() =>
        Workflow.Ephemeral<Cart>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Cart>(cart => cart)
            .End(s => checked(s.Value.Units * s.Value.UnitCents))
            .Build();

    public static async Task<string> RunAsync(CancellationToken token)
    {
        await using var provider = Local();
        var checkout = Registry(provider).Register(Total()).GetHandleOrThrow();

        // Keep the same key if the browser resubmits this checkout.
        var key = StartIdempotencyKey.Create("checkout-291");
        var order = await checkout.StartOrGetAsync(new Cart(2, 799), key, token);
        return $"Order 291 totals {await order.WaitForOutputAsync(token)} cents";
    }
}
