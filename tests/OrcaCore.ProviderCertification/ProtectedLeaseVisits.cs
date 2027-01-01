using System.Collections.Concurrent;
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
        Func<ProviderCommitBatch?> lastCommit, CancellationToken token, bool afterYield = false, Func<bool>? until = null)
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
            if (!CanResume(result) || until?.Invoke() == true) return result;
        }

        throw new InvalidOperationException("Protected lease fixture exceeded its visit bound.");
    }

    // For runtimes whose commits the fixture does not intercept. The stored position
    // proves progress instead of the exact wake.
    internal static async Task<DurableSegmentResult> DriveAsync(
        DurableWorkflowRuntime runtime, InstanceId instance, IWorkflowEventStore events, CancellationToken token,
        Func<bool>? until = null)
    {
        for (var turn = 0; turn < 16; turn++)
        {
            var before = (await events.LoadCheckpointAsync(instance, token)).Value.StreamVersion;
            var result = await runtime.DriveAsync(instance, token);
            if (!CanResume(result) || until?.Invoke() == true) return result;
            var after = (await events.LoadCheckpointAsync(instance, token)).Value.StreamVersion;
            Assert.True(after.Value > before.Value, "A fresh visit must make progress before another yield.");
        }

        throw new InvalidOperationException("Protected lease fixture exceeded its visit bound.");
    }

    // A follow-up segment has one second (DR-083). After a host stall it can run out before
    // its first command, although an earlier segment of the same visit committed. Such a
    // result has no message. A refused entry (live owner, busy step) has one and is final here.
    private static bool CanResume(DurableSegmentResult result) =>
        result.Outcome is DurableSegmentOutcome.Yielded or DurableSegmentOutcome.PolicyBoundary ||
        result is { Outcome: DurableSegmentOutcome.BudgetExhausted, CommittedProgress: true } or
            { Outcome: DurableSegmentOutcome.BudgetExhausted, Message: null };

    // StartOrGet drives a visit but does not return its outcome.
    internal sealed class StartOutcomes : IDurableDriverObserver
    {
        private readonly ConcurrentDictionary<DefinitionId, string> last = new();

        internal void AssertResumable(DefinitionId definition) => Assert.Contains(last.GetValueOrDefault(definition), new[]
        {
            nameof(DurableSegmentOutcome.Yielded), nameof(DurableSegmentOutcome.PolicyBoundary),
            nameof(DurableSegmentOutcome.BudgetExhausted)
        });

        public ValueTask OnSegmentCompletedAsync(DurableDriverSegmentObservation observation, CancellationToken cancellationToken)
        {
            last[observation.DefinitionId] = observation.Outcome;
            return ValueTask.CompletedTask;
        }

        public ValueTask OnContinuationStartedAsync(DurableContinuationObservation observation,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
