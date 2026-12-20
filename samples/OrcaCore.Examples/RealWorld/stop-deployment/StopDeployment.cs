using OrcaCore.Hosting;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class StopDeployment
{
    public static WorkflowEventContract Approval { get; } = Signal("release-approved");

    public static DurableWorkflowDefinition<string, string> Deployment() =>
        Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(version => version)
            .Wait(Approval, s => CorrelationId.Create(s.Value))
            .End(s => $"deployed {s.Value}")
            .Build();

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var release = await Start(services, Deployment(), "v17", "deploy-17", ct);
        // Operations withdrew the release before the approval arrived.
        await release.TerminateAsync(ct);
        return $"release {(await release.GetSnapshotAsync(ct)).Status}";
    }, token, services => services.AddOrcaCoreEventReader(Approval));
}
