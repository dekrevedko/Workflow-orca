using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;

namespace OrcaCore.ProviderCertification;

// These fixtures run the driver directly, with no background worker. At a DR-083
// yield require the DR-034 wake in the last successful append before a fresh visit.
internal static class ProtectedLeaseVisits
{
    internal static async Task<DurableSegmentResult> DriveAsync(
        DurableWorkflowRuntime runtime, InstanceId instance, IWorkflowOutboxStore outbox,
        Func<ProviderCommitBatch?> lastCommit, CancellationToken token, bool afterYield = false)
    {
        HashSet<OutboxRecordId> seen = [];
        for (var turn = 0; turn < 16; turn++)
        {
            if (afterYield || turn > 0)
            {
                var batch = lastCommit();
                Assert.NotNull(batch);
                var row = Assert.Single(batch.OutboxRecords, item => item.Kind == OutboxKinds.Continue);
                Assert.Equal(instance, DurableContinuationSignal.Deserialize(row.Payload).InstanceId);
                Assert.True(seen.Add(row.OutboxRecordId), "A fresh visit must make progress before another yield.");
                Assert.Equal(OutboxRecordState.Pending, (await outbox.GetStateAsync(row.OutboxRecordId, token)).Value);
            }

            var result = await runtime.DriveAsync(instance, token);
            if (result.Outcome is not (DurableSegmentOutcome.Yielded or DurableSegmentOutcome.PolicyBoundary)
                && result is not { Outcome: DurableSegmentOutcome.BudgetExhausted, CommittedProgress: true })
                return result;
        }

        throw new InvalidOperationException("Protected lease fixture exceeded its visit bound.");
    }
}
