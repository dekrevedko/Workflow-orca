using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class Fulfillment
{
    private sealed record Purchase(string OrderId, int Requested, int Available, int BalanceCents);
    private sealed record Checks(string OrderId, bool InStock, bool Paid);

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var stock = Workflow.Durable<Purchase>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Purchase>(order => order)
            .End(s => s.Value.Available >= s.Value.Requested).Build();
        var payment = Workflow.Durable<Purchase>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Purchase>(order => order)
            .End(s => s.Value.BalanceCents == 0).Build();
        var decision = Workflow.Durable<Checks>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Checks>(checks => checks)
            .End(s => s.Value.InStock && s.Value.Paid ? $"ship {s.Value.OrderId}" : $"hold {s.Value.OrderId}").Build();
        var catalog = Registry(services);
        catalog.Register(stock).GetHandleOrThrow();
        catalog.Register(payment).GetHandleOrThrow();
        catalog.Register(decision).GetHandleOrThrow();

        var graph = Dag.Dag.Define<Purchase>(DefinitionId.New(), DefinitionVersion.Initial);
        var inventory = graph.Node(DagNodeId.Create("inventory"), stock.Reference).MapInput(c => c.RunInput);
        var funds = graph.Node(DagNodeId.Create("payment"), payment.Reference).MapInput(c => c.RunInput);
        // Only dispatch needs both answers. Inventory and payment can run independently.
        var dispatch = graph.Node(DagNodeId.Create("dispatch"), decision.Reference).DependsOn(inventory, funds)
            .MapInput(c => new Checks(c.RunInput.OrderId, c.OutputOf(inventory), c.OutputOf(funds)));
        var workflow = services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();

        async Task<string> Evaluate(Purchase order)
        {
            var run = (await workflow.StartOrGetAsync(order, StartIdempotencyKey.Create(order.OrderId), ct)).GetHandleOrThrow();
            var terminal = await run.WaitForTerminalAsync(ct);
            if (terminal.Status != DagRunStatus.Succeeded)
                throw new InvalidOperationException($"Fulfillment DAG ended {terminal.Status}.");
            return await run.GetOutputAsync(dispatch, ct) is DagNodeOutputResult<string>.Available result
                ? result.Output : throw new InvalidOperationException("No dispatch decision.");
        }

        var paid = await Evaluate(new Purchase("A", 2, 3, 0));
        var unpaid = await Evaluate(new Purchase("B", 1, 4, 700));
        var shortfall = await Evaluate(new Purchase("C", 3, 1, 0));
        return $"{paid}, {unpaid}, {shortfall}";
    }, token, services => services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 }));
}
