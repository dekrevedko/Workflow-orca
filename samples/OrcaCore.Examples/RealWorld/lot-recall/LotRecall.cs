using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class LotRecall
{
    private static readonly WorkflowEventContract Recalled = Signal("lot-recalled");

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var watch = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(lot => lot)
            .Wait(Recalled, s => CorrelationId.Create(s.Value))
            .End(s => $"quarantine {s.Value}")
            .Build();
        var target = await Start(services, watch, "lot-6", "watch-6", ct);
        var other = await Start(services, watch, "lot-7", "watch-7", ct);
        // Fanout selects the definition. The lot number selects the matching wait.
        var recall = WorkflowInboundEvent.Create(Recalled, EventId.Create("recall-6"), CorrelationId.Create("lot-6"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.DefinitionFanout(watch.DefinitionId));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        await DeliverAsync(ingress, recall, ct);
        var decision = await target.WaitForOutputAsync(ct);
        var status = (await other.GetSnapshotAsync(ct)).Status;
        await other.RequestCancellationAsync(ct);
        return $"{decision}, lot-7 {status}";
    }, token, services => services.AddOrcaCoreEventReader(Recalled));
}
