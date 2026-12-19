using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Outbox;

internal static class OutboxClaimCleanup
{
    // Release is conditional on Claimed state AND the exact dispatch attempt.
    // Settled records and claims taken over by another host are immutable here.
    internal static async Task ReleaseOutstandingAsync(IWorkflowOutboxStore store, IEnumerable<OutboxWrite> batch)
    {
        List<Exception>? failures = null;
        foreach (var claim in batch)
        {
            try
            {
                await store.ReleaseAsync(claim.OutboxRecordId, claim.DispatchAttempt, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }
        }
        if (failures is not null) throw new AggregateException("Unable to release all outbox claims.", failures);
    }
}
