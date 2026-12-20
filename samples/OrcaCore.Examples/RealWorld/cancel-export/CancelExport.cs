using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class CancelExport
{
    public static EphemeralWorkflowDefinition<string, string> Archive()
    {
        var ready = WorkflowEventContract.Create(EventName.Create("archive-ready"), EventContractVersion.Initial);
        return Workflow.Ephemeral<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(job => job)
            .Wait(ready, s => CorrelationId.Create(s.Value))
            .End(s => $"{s.Value}.zip")
            .Build();
    }

    public static async Task<string> RunAsync(CancellationToken token)
    {
        await using var provider = Local();
        var workflow = Registry(provider).Register(Archive()).GetHandleOrThrow();
        var job = (await workflow.StartOrGetAsync("audit", StartIdempotencyKey.Create("export-9"), token)).GetHandleOrThrow();
        await job.RequestCancellationAsync(token);
        // Wait until the worker has released its resources before closing the host.
        await job.WaitForSettlementAsync(token);
        return $"export {(await job.GetSnapshotAsync(token)).Status}";
    }
}
