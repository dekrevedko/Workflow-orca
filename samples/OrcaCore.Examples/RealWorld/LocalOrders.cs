namespace OrcaCore.Examples;

public static partial class RealWorldExamples
{
    private sealed record Order(int Units, int UnitCents, int DiscountPercent = 0);

    private static async Task<string> Wholesale(CancellationToken token)
    {
        var pricing = Workflow.Ephemeral<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Order>(order => order)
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

    private sealed record Load(int Remaining, int Full);

    private static async Task<string> Pallets(CancellationToken token)
    {
        var pack = Workflow.Ephemeral<Load>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(cases => new Load(cases, 0))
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

    private sealed record Parcel(int Kilos, int Rate = 0);

    private static async Task<string> ParcelRate(CancellationToken token)
    {
        var compare = Workflow.Ephemeral<Parcel>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(weight => new Parcel(weight))
            .Parallel<int>(rates => rates
                .Branch<int>(AuthoredBranchId.Create("courier"), s => s.Value.Kilos,
                    b => b.Return(kg => 200 + 90 * kg.Value))
                .Branch<int>(AuthoredBranchId.Create("postal"), s => s.Value.Kilos,
                    b => b.Return(kg => 450 + 30 * kg.Value)))
            .WhenAll((parcel, rates) => parcel.Value with { Rate = rates.Min(r => r.Result) })
            .End(s => $"{s.Value.Kilos} kg for {s.Value.Rate} cents")
            .Build();
        return await RunLocal(compare, 6, "parcel-6", token);
    }

    private sealed record Supply(int Requested, int Confirmed = 0, int Offline = 0);

    private static async Task<string> SupplierOutage(CancellationToken token)
    {
        var source = Workflow.Ephemeral<Supply>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(quantity => new Supply(quantity))
            .Parallel<int>(suppliers => suppliers
                .Branch<int>(AuthoredBranchId.Create("local"), s => s.Value.Requested,
                    b => b.Return(q => Math.Min(7, q.Value)))
                .Branch<int>(AuthoredBranchId.Create("remote"), s => s.Value.Requested,
                    b => b.Then(_ => ValueTask.FromException(new IOException("Supplier offline"))).Return(q => q.Value)))
            .WhenAllOutcomes((s, results) => s.Value with
            {
                Confirmed = results.OfType<BranchOutcome<int>.Succeeded>().Sum(r => r.Result),
                Offline = results.Count(r => r is BranchOutcome<int>.Failed)
            })
            .End(s => $"{s.Value.Confirmed} confirmed, {s.Value.Requested - s.Value.Confirmed} backordered, {s.Value.Offline} offline")
            .Build();
        return await RunLocal(source, 12, "parts-12", token);
    }

    private sealed record Import(string[] Rows, int[] Prices, int Rejected);

    private static async Task<string> CatalogImport(CancellationToken token)
    {
        var import = Workflow.Ephemeral<Import>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string[]>(rows => new Import(rows, [], 0))
            .ForEach<string, string, int>(s => s.Value.Rows, ForEachOptions.Create(maxItems: 100, maxConcurrency: 3),
                row => row.Item, body => body.Then(context =>
                {
                    if (!int.TryParse(context.State, out var cents) || cents <= 0)
                        throw new FormatException("Price must be positive cents.");
                    return ValueTask.CompletedTask;
                }).Return(s => int.Parse(s.Value)))
            .WhenAllOutcomes((s, results) => s.Value with
            {
                Prices = results.OfType<ForEachItemOutcome<int>.Succeeded>().Select(r => r.Result).ToArray(),
                Rejected = results.Count(r => r is ForEachItemOutcome<int>.Failed)
            })
            .End(s => $"prices {string.Join(",", s.Value.Prices)}, {s.Value.Rejected} rejected")
            .Build();
        return await RunLocal(import, ["450", "N/A", "-1", "125"], "catalog-1", token);
    }

    private static readonly TransientPoolName Printer = TransientPoolName.Create("shipping-printer");

    private sealed class PrintLabel : IStep<string>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
        {
            context.ReplaceState($"SHIP-{context.State.ToUpperInvariant()}");
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static async Task<string> LabelPrinter(CancellationToken token)
    {
        var labels = Workflow.Ephemeral<string[]>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string[]>(ids => ids)
            .ForEach<string, string, string>(s => s.Value, ForEachOptions.Create(maxItems: 20, maxConcurrency: 3),
                item => item.Item, body => body.Then<PrintLabel>().WithTransientPool(Printer).Return(s => s.Value))
            .WhenAll((_, labels) => labels.Select(label => label.Result).ToArray())
            .End(s => string.Join(",", s.Value))
            .Build();
        return await RunLocal(labels, ["b2", "a1", "c3"], "labels", token);
    }

    private static async Task<string> Checkout(CancellationToken token)
    {
        var checkout = Workflow.Ephemeral<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Order>(order => order)
            .End(s => s.Value.Units * s.Value.UnitCents)
            .Build();
        await using var provider = Local();
        var handle = Registry(provider).Register(checkout).GetHandleOrThrow();
        var key = StartIdempotencyKey.Create("checkout-291");
        var order = new Order(2, 799);
        var first = (await handle.StartOrGetAsync(order, key, token)).GetHandleOrThrow();
        var retry = await handle.StartOrGetAsync(order, key, token);
        var changed = await handle.StartOrGetAsync(order with { Units = 3 }, key, token);
        Require(retry is WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted { WasExisting: true }
            && retry.GetHandleOrThrow().InstanceId.Equals(first.InstanceId), "Duplicate checkout created a new order.");
        Require(changed is WorkflowStartResult<WorkflowInstanceHandle<int>>.Conflict, "Changed cart reused the key.");
        return $"one order for {await first.WaitForOutputAsync(token)} cents, changed cart rejected";
    }
}
