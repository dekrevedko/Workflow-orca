using OrcaCore.Hosting;

namespace OrcaCore.Examples;

internal static class TerminalExample
{
    internal static Task<string> RunAsync(CancellationToken token)
    {
        var paid = ExampleHost.Signal("invoice-paid");
        return ExampleHost.WithWorker(async (services, ct) =>
        {
            var registry = ExampleHost.Registry(services);
            var record = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<int>(invoice => invoice).End(WorkflowOutcomeName.Create("recorded")).Build();
            var accepted = await registry.Register(record).GetHandleOrThrow()
                .StartOrGetAsync(42, StartIdempotencyKey.Create("record-42"), ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var completed = await accepted.GetHandleOrThrow().WaitForTerminalAsync(deadline.Token);

            var collect = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<int>(invoice => invoice)
                .Wait(paid, _ => CorrelationId.Create("invoice-42"))
                .End().Build();
            var definition = registry.Register(collect).GetHandleOrThrow();
            var started = await definition.StartOrGetAsync(42, StartIdempotencyKey.Create("collect-42"), ct);
            var invoice = started.GetHandleOrThrow();

            // Explicit workflow cancellation is separate from the observer's deadline.
            await invoice.RequestCancellationAsync(ct);
            var reopened = await definition.GetInstanceAsync(invoice.InstanceId, ct);
            var cancelled = await reopened.WaitForTerminalAsync(deadline.Token);
            if (completed.Status != WorkflowInstanceStatus.Completed || cancelled.Status != WorkflowInstanceStatus.Cancelled)
                throw new InvalidOperationException($"Unexpected outcomes {completed.Status}, {cancelled.Status}.");
            return $"Invoice 42 registration {completed.Status}, collection {cancelled.Status}.";
        }, token, services => services.AddOrcaCoreEventReader(paid));
    }
}
