using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    // One admitted run leaves a child start and an unaddressed progression notice in the outbox.
    internal static async Task<Guid> SeedOutboxAsync(IWorkflowEventStore store, CancellationToken token)
    {
        var run = Initial();
        Assert.True((await store.AppendAsync(Creation(run), token)).IsSuccess);
        var lease = await store.AcquireDagRunLeaseAsync(Request(run.RunId), token);
        Assert.Equal(DagRunLeaseOutcomeV1.Granted, lease.Outcome);
        Assert.True((await store.AppendAsync(Admit(run, lease.Fence!), token)).IsSuccess);
        Assert.Equal(DagRunLeaseOutcomeV1.Released, (await store.ReleaseDagRunLeaseAsync(lease.Fence!, token)).Outcome);
        return run.RunId;
    }
}
