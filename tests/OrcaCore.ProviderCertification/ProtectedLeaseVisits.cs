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
        Func<ProviderCommitBatch?> lastCommit, CancellationToken token, bool afterYield = false, Func<bool>? until = null,
        DurableSegmentResult? prior = null)
    {
        // The caller made the first visit, which counts towards the bound. Resume only what it allows.
        if (prior is not null && (!CanResume(prior) || until?.Invoke() == true)) return prior;
        HashSet<OutboxRecordId> seen = [];
        for (var turn = prior is null ? 0 : 1; turn < 16; turn++)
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
            var before = await VersionAsync();
            var result = await runtime.DriveAsync(instance, token);
            if (!CanResume(result) || until?.Invoke() == true) return result;
            Assert.True((await VersionAsync()).Value > before.Value, "A fresh visit must make progress before another yield.");
        }

        throw new InvalidOperationException("Protected lease fixture exceeded its visit bound.");

        // A new start has no checkpoint yet.
        async Task<StreamVersion> VersionAsync() => (await new DurableAggregateLoader(events).LoadAsync(instance, token)).StreamVersion;
    }

    // Commits a start without its visit. The caller then drives the first visit itself and
    // gets its result, which the runtime's StartOrGet does not return. DriveAsync is the
    // same visit that StartOrGet makes after this commit.
    internal static async Task<StartOrGetResult> StartAsync<TInput>(DurableCommandProcessor processor,
        DurableWorkflowRuntime runtime, string key, DefinitionId definition, DefinitionVersion version, TInput input,
        DateTimeOffset now, CancellationToken token)
    {
        var captured = DurableStartInput.Capture(input);
        var start = await new DurableStartService(processor).StartOrGetAsync(new StartOrGetRequest(key, definition, version,
            runtime.Definitions.ResolveBinding(definition, version)!.Fingerprint, captured.Fingerprint.Value, captured.Payload, now), token);
        Assert.True(start.Created);
        return start;
    }

    // A follow-up segment has one second (DR-083). After a host stall it can run out before
    // its first command, although an earlier segment of the same visit committed. Only the
    // time and command limits return BudgetExhausted without a message. Every refusal (live
    // owner, busy step, early retry, incompatible worker) has one and is final here, even
    // when the segment had already committed.
    private static bool CanResume(DurableSegmentResult result) =>
        result.Outcome is DurableSegmentOutcome.Yielded or DurableSegmentOutcome.PolicyBoundary ||
        result is { Outcome: DurableSegmentOutcome.BudgetExhausted, Message: null };
}
