using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class PickupExpiry
{
    public static async Task<string> RunAsync(CancellationToken token)
    {
        var scan = WorkflowEventContract.Create(EventName.Create("locker-opened"), EventContractVersion.Initial);
        var pickup = Workflow.Ephemeral<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(locker => locker)
            // Compress the whole collection window for this console run.
            .CompleteWithin(TimeSpan.FromMilliseconds(250))
            .Wait(scan, s => CorrelationId.Create(s.Value))
            .End(s => s.Value)
            .Build();
        try
        {
            var locker = await RunLocal(pickup, "locker-9", "pickup-9", token);
            return $"Collected from {locker}";
        }
        catch (WorkflowOutputUnavailableException error) when (error.Status == WorkflowInstanceStatus.TimedOut)
        {
            return $"uncollected parcel: {error.Status}";
        }
    }
}
