using OrcaCore.Abstractions.Providers;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task<(ProviderCommitBatch Batch, global::OrcaCore.Abstractions.Providers.Dag.DagRunSubscriptionV1 Subscription)>
        PrepareNativeFaultAsync(IWorkflowEventStore store, CancellationToken token)
    {
        var run = await WakeRun.CreateAsync(store, 1, token);
        // Acquire before the committed baseline. Keep this fence unchanged through abort/retry.
        return (await run.PrepareAsync(token), run.Subscription);
    }
}
