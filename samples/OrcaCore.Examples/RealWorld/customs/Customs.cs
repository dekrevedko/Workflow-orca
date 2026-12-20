using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class Customs
{
    private static readonly WorkflowEventContract Cleared = Signal("customs-cleared");

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var release = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(container => container)
            .Wait(Cleared, shipment => CorrelationId.Create(shipment.Value))
            .End(shipment => $"release {shipment.Value}")
            .Build();

        var workflow = Registry(services).Register(release).GetHandleOrThrow();

        // The port can send clearance before the carrier imports the manifest.
        var early = WorkflowInboundEvent.Create(Cleared, EventId.Create("clear-38"), CorrelationId.Create("box-38"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Correlation(release.DefinitionId));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        await DeliverAsync(ingress, early, ct);
        var start = await workflow.StartOrGetAsync("box-38", StartIdempotencyKey.Create("manifest-38"), ct);
        return await start.WaitForOutputAsync(ct);
    }, token, services => services.AddOrcaCoreEventReader(Cleared));
}
