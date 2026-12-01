using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task ManagementQuarantineAgeAsync(Fixture f, ServiceProvider reader,
        ConfirmationEventView events, Func<IServiceCollection> services)
    {
        var actor = f.Actor(); var failed = new TaskCompletionSource<NativeCut>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<(NativeCut Cut, long PriorW, string PriorPhase, DateTimeOffset At)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = new ConcurrentDictionary<ProviderCommitBatch, (long W, string Phase)>(ReferenceEqualityComparer.Instance);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); f.Finally.Add(() => resume.TrySetResult());
        actor.Before = async (batch, ct) =>
        {
            if (f.Lease is null || batch.Checkpoint is not { } next) return;
            var after = DurableExecutionEnvelopeV2.Deserialize(next.Payload).OwnedObligations.SingleOrDefault(row => row.ProtectionToken == f.Lease.ProtectionToken);
            if (after?.LeasePhase != "Quarantined") return;
            var prior = (await f.EventStore.LoadCheckpointAsync(f.Owner, ct)).Value;
            var previous = ConfirmationLease(prior, LeaseProtectionToken.Parse(f.Lease.ProtectionToken!));
            if (prior.StreamVersion == batch.ExpectedVersion && previous.LeasePhase != "Quarantined")
                prepared.TryAdd(batch, (prior.StreamVersion.Value, previous.LeasePhase!));
        };
        actor.After = async (cut, ct) =>
        {
            if (f.Lease is null || cut.Batch.Checkpoint is not { } cp) return;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(cp.Payload);
            var lease = envelope.OwnedObligations.SingleOrDefault(row => row.ProtectionToken == f.Lease.ProtectionToken);
            if (lease?.LeasePhase == "Quarantined" && prepared.TryRemove(cut.Batch, out var prior))
            {
                Assert.NotEmpty(cut.Batch.Events);
                entered.TrySetResult((cut, prior.W, prior.Phase, cut.Batch.Events.Select(row => row.OccurredAt).Distinct().Single()));
            }
            // The pause is selected from the actual failed child, independently of the timestamp assertion.
            if (envelope.Fibers.Any(row => row.FiberId == f.Lease.FiberId && row.Phase == DurableFiberPhase.Failed) && failed.TrySetResult(cut))
                await resume.Task.WaitAsync(ct);
        };
        var running = StartOwnerAsync(f, actor);
        try
        {
            await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R07.AgePhysicalChildEntered:");
            f.Clock.Advance(Timeout); await AwaitSignalAsync(f, f.TimeoutObserved.Task, running, "R07.AgePhysicalChildCancelled:");
            await QueueRivalAsync(f); f.FirstReturn.TrySetResult();
            await AwaitSignalAsync(f, failed.Task, running, "R07.AgeNativeFailedChildCut:");
            Assert.True(entered.Task.IsCompletedSuccessfully, "R07.AgeFirstEntryNativeWitness:"); var firstEntry = await entered.Task;
            Assert.NotEqual("Quarantined", firstEntry.PriorPhase);
            Assert.Equal(firstEntry.PriorW, firstEntry.Cut.Batch.ExpectedVersion.Value);
            Assert.Equal(firstEntry.PriorW + firstEntry.Cut.Batch.Events.Count, firstEntry.Cut.W);
            var history = await f.HistoryAsync();
            Assert.Equal(firstEntry.Cut.Batch.Events.Select(row => row.EventId), history.Skip(checked((int)firstEntry.PriorW))
                .Take(firstEntry.Cut.Batch.Events.Count).Select(row => row.EventId));
            Assert.NotNull(f.FirstAuthorTask); await f.FirstAuthorTask.WaitAsync(f.Ct); Assert.True(f.FirstAuthorTask.IsCompleted);
            Assert.Equal(1, f.OwnerCalls); Assert.Equal(0, f.LiveCalls); Assert.Equal(0, f.AfterMergeCalls);
            var checkpoint = await f.CheckpointAsync(); var entryProjection = Assert.Single(await f.ProjectionStore.ListLeaseRecoveryCandidatesAsync(f.Ct), row => row.InstanceId.Equals(f.Owner));
            var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
            Assert.NotEqual(WorkflowInstanceStatus.Completed, checkpoint.Status); Assert.Equal("Quarantined", ConfirmationLease(checkpoint, token).LeasePhase);
            Assert.Equal(f.Original, await f.TicketsAsync(f.Owner)); Assert.Empty(await f.TicketsAsync(f.Rival));
            Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
            var g = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            {
                phase = "R07-first-Q-native-entry-witness", InstanceId = f.Owner, token,
                priorW = firstEntry.PriorW, priorPhase = firstEntry.PriorPhase, entryW = firstEntry.Cut.W, entryAt = firstEntry.At,
                events = firstEntry.Cut.Batch.Events.Select(row => new { type = row.GetType().FullName, row.EventId, row.OccurredAt }),
                currentW = checkpoint.StreamVersion.Value, entryProjection.UpdatedAt, G = g.Version, f.OwnerCalls, f.LiveCalls
            }));
            var first = await ReadManagementAsync(f, reader, token, "R07-Q-time-before-parent-progress", observedEvents: events);
            AssertManagementGroup(first, f.Original, "R07.AgeInitialFullGroup:");
            var elapsed = TimeSpan.FromMinutes(5); f.Clock.Advance(elapsed);
            await using var freshRoot = ManagementRoot(f, () => services().AddTransient(_ => new Body(f)).AddTransient(_ => new AfterMerge(f)), events);
            var fresh = freshRoot.GetRequiredService<DurableWorkflowRuntime>(); fresh.RegisterDefinition(f.OwnerDefinition);
            _ = await fresh.DriveAsync(f.Owner, f.Ct);
            Assert.Equal(WorkflowInstanceStatus.Completed, (await f.CheckpointAsync()).Status);
            Assert.Equal(1, f.MergeCalls); Assert.Equal(1, f.AfterMergeCalls); Assert.Equal(1, f.OwnerCalls); Assert.Equal(0, f.LiveCalls);
            var after = await f.CheckpointAsync(); Assert.True(after.StreamVersion.Value > checkpoint.StreamVersion.Value);
            var laterProjection = Assert.Single(await f.ProjectionStore.ListLeaseRecoveryCandidatesAsync(f.Ct), row => row.InstanceId.Equals(f.Owner));
            var parentEvents = (await f.HistoryAsync()).Skip(checked((int)checkpoint.StreamVersion.Value)).ToArray();
            Assert.NotEmpty(parentEvents); Assert.Equal(f.Clock.Now, parentEvents.Max(row => row.OccurredAt));
            Assert.True(laterProjection.UpdatedAt > entryProjection.UpdatedAt); Assert.Equal(parentEvents.Max(row => row.OccurredAt), laterProjection.UpdatedAt);
            Assert.Equal(firstEntry.At + elapsed, laterProjection.UpdatedAt);
            Assert.Equal("Quarantined", ConfirmationLease(after, token).LeasePhase); Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
            Assert.Empty(await f.TicketsAsync(f.Rival)); Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
            Assert.Equal(g.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.Equal(g.Record!.Payload.ToArray(), (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload.ToArray());
            var existing = await ReadManagementAsync(f, reader, token, "R07-Q-time-after-parent-existing-root", observedEvents: events);
            await using var cold = ManagementRoot(f, services, events, reusePools: false);
            var restarted = await ReadManagementAsync(f, cold, token, "R07-Q-time-after-parent-cold-root", observedEvents: events);
            AssertManagementGroup(existing, f.Original, "R07.AgeExistingRootFullGroup:"); AssertManagementGroup(restarted, f.Original, "R07.AgeColdRootFullGroup:");
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            {
                phase = "R07-Q-time-native-discriminator", enteredAt = firstEntry.At, parentUpdatedAt = laterProjection.UpdatedAt,
                entryW = firstEntry.Cut.W, parentW = after.StreamVersion.Value, G = g.Version,
                firstTime = first.QuarantinedAt, existingTime = existing.QuarantinedAt, coldTime = restarted.QuarantinedAt,
                f.OwnerCalls, f.RivalCalls, f.LiveCalls, f.MergeCalls, f.AfterMergeCalls
            }));
            Assert.True(first.QuarantinedAt == firstEntry.At && existing.QuarantinedAt == firstEntry.At && restarted.QuarantinedAt == firstEntry.At,
                "R07.QuarantineTimeTracksEntry: parent progress cannot replace the original quarantine entry time");
        }
        finally
        {
            resume.TrySetResult(); await running.WaitAsync(f.Ct);
            Assert.Equal(1, f.OwnerCalls); Assert.Equal(0, f.LiveCalls); Assert.Equal(1, f.MergeCalls); Assert.Equal(1, f.AfterMergeCalls);
        }
    }
}
