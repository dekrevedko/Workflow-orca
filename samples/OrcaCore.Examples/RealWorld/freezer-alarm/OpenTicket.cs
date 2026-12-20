using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class OpenTicket
{
    private static readonly WorkflowEventContract Alarm = Signal("freezer-alarm");

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var incident = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(site => site)
            .Wait(Alarm, s => CorrelationId.Create(s.Value))
            .End(s => $"page maintenance at {s.Value}")
            .Build();
        var handle = Registry(services).Register(incident).GetHandleOrThrow();
        var key = StartIdempotencyKey.Create("alarm-4");
        // The first alarm can open a ticket even when no instance exists yet.
        var message = WorkflowInboundEvent.Create(Alarm, EventId.Create("alert-4"), CorrelationId.Create("store-4"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.StartOrDeliver<string>(
                incident.DefinitionId, incident.DefinitionVersion, key, "store-4"));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        await DeliverAsync(ingress, message, ct);
        var ticket = await handle.StartOrGetAsync("store-4", key, ct);
        return await ticket.WaitForOutputAsync(ct);
    }, token, services => services.AddOrcaCoreEventReader(Alarm));
}
