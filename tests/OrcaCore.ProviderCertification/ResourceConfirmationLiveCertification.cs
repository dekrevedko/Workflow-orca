using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class ResourceConfirmationLiveCertification
{
    public static Task RunAsync(Func<IServiceCollection> services, Type? providerType) =>
        ResourceSettlementCertification.RunLiveConfirmationAsync(services, providerType);
}

public static partial class ResourceSettlementCertification
{
    internal static async Task RunLiveConfirmationAsync(Func<IServiceCollection> services, Type? providerType,
        bool withDeadline = false, bool advanceParent = false, bool oneCommandVisits = false, bool refuseEntry = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var f = new Fixture(services, deadline.Token, Case.FailedOutcomeQuarantinesBeforeMerge, TimeSpan.FromHours(2), withDeadline: withDeadline);
        await f.InitializeAsync(providerType);
        if (oneCommandVisits) f.Budget = new(1, TimeSpan.FromSeconds(30));
        var actor = f.Actor(); f.Budget = null; var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); f.Finally.Add(() => resume.TrySetResult());
        IDisposable? busy = null; f.Finally.Add(() => busy?.Dispose());
        // Refuse the entry that follows the committed admission once, then allow it. A stalled
        // segment reports the same outcome, so free the step only after one that ended in time.
        var limit = DurableDriverBudget.Default.ForSharedTurn().MaxSegmentDuration;
        actor.Segment = segment =>
        {
            if (busy is null || segment.Outcome != nameof(DurableSegmentOutcome.BudgetExhausted) || segment.Duration >= limit) return;
            busy.Dispose(); busy = null;
        };
        actor.After = async (cut, ct) =>
        {
            if (refuseEntry && cut.Batch.Checkpoint?.LastStepPath?.EndsWith(":attempt-admission", StringComparison.Ordinal) == true)
            {
                refuseEntry = false;
                busy = Assert.IsAssignableFrom<IDisposable>(actor.Processor.TryEnterStep(cut.Batch.StreamId.InstanceId, ct));
            }
            if (f.Lease is null || cut.Batch.Checkpoint is not { } cp) return;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(cp.Payload);
            if (envelope.Fibers.Any(row => row.FiberId == f.Lease.FiberId && row.Phase == DurableFiberPhase.Failed) && failed.TrySetResult())
                await resume.Task.WaitAsync(ct);
        };
        var running = StartOwnerAsync(f, actor, toCompletion: advanceParent, until: advanceParent ? null : failed.Task);
        try
        {
            await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R06.LiveChildPhysicalEntry");
            f.Clock.Advance(Timeout); await AwaitSignalAsync(f, f.TimeoutObserved.Task, running, "R06.LiveChildTimeout");
            await QueueRivalAsync(f); f.FirstReturn.TrySetResult();
            await AwaitSignalAsync(f, failed.Task, running, "R06.LiveChildNativeQuarantine");
            // Logical exhaustion can precede physical return. Join the author
            // before supplying trusted evidence that protected work has stopped.
            await f.FirstAuthorTask!.WaitAsync(f.Ct);
            Assert.True(f.FirstAuthorTask.IsCompleted); Assert.Equal(0, f.LiveCalls);
            var checkpoint = await f.CheckpointAsync(); var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
            Assert.NotEqual(WorkflowInstanceStatus.Completed, checkpoint.Status);
            Assert.Equal("Quarantined", ConfirmationLease(checkpoint, token).LeasePhase);
            Assert.Equal(f.Original, await f.TicketsAsync(f.Owner)); Assert.Equal(0, f.AfterMergeCalls);
            var priorFailures = (await f.HistoryAsync()).OfType<WorkflowStepFailedEvent>().Select(row => row.EventId).ToArray();
            var confirmation = StopConfirmationId.Create("live-returned-" + f.Partition.Value);
            if (advanceParent)
            {
                await ConfirmAcrossParentProgressAsync(f, services, token, confirmation, checkpoint, resume, running);
                return;
            }
            Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(new(f.Owner,
                f.Lease.HolderKey!, token, confirmation, f.Clock.Now), f.Ct));
            var g = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
            if (withDeadline)
            {
                // The original owner is still paused. The independent release
                // wake must not obstruct a workflow deadline on the next turn.
                var replacement = f.Actor();
                f.Clock.Advance(TimeSpan.FromMinutes(3));
                var clock = Assert.IsAssignableFrom<IFencedTimerScheduler>(replacement.CommandRuntime.Authority)
                    .InstanceAuthorityClock;
                var saved = clock.TestUtcNow;
                try
                {
                    clock.TestUtcNow = () => f.Clock.Now;
                    await replacement.Runtime.DriveAsync(f.Owner, f.Ct);
                    Assert.Equal(WorkflowInstanceStatus.TimedOut, (await f.CheckpointAsync()).Status);
                    await replacement.Runtime.DriveAsync(f.Owner, f.Ct);
                    Assert.Equal("Released", ConfirmationLease(await f.CheckpointAsync(), token).LeasePhase);
                    Assert.Equal(confirmation.Value, ConfirmationLease(await f.CheckpointAsync(), token).AcceptedConfirmationId);
                    Assert.Equal(0, f.MergeCalls);
                    Assert.Equal(0, f.AfterMergeCalls);
                    Assert.Equal(g, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
                }
                finally { clock.TestUtcNow = saved; }
                resume.TrySetResult();
                await running.WaitAsync(f.Ct);
                return;
            }
            var pools = new ConfirmationPoolView(f.Pools, f, true);
            // This root owns only the parent continuation; the failed child's physical Task is joined.
            await using var root = ConfirmationRoot(f, () => services().AddTransient(_ => new Body(f)).AddTransient(_ => new AfterMerge(f)),
                pools, new ConfirmationEventView { Inner = f.EventStore });
            await InstanceOwnerTests.ExpireOwnerAsync(f.EventStore, f.Owner, f.Ct);
            var fresh = root.GetRequiredService<DurableWorkflowRuntime>(); fresh.RegisterDefinition(f.OwnerDefinition);
            await f.ObserveAsync("R06-live-parent-before-mismatched-receipt");
            await fresh.DriveAsync(f.Owner, f.Ct);
            await f.ObserveAsync("R06-live-parent-after-mismatched-receipt");
            var retained = ConfirmationLease(await f.CheckpointAsync(), token);
            Assert.True(retained.LeasePhase == "Quarantined" && retained.AcceptedConfirmationId is null,
                "R06.LiveMismatchKeepsQuarantine: detached child receipt mismatch cannot become LeaseLost, Released or an accepted confirmation");
            Assert.True(pools.DecoratedReads > 0);
            Assert.Equal(priorFailures, (await f.HistoryAsync()).OfType<WorkflowStepFailedEvent>().Select(row => row.EventId));
            Assert.Equal(1, f.OwnerCalls); Assert.Equal(0, f.LiveCalls); Assert.Equal(g, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.Empty(await f.TicketsAsync(f.Owner)); Assert.Equal(2, (await f.TicketsAsync(f.Rival)).Length);
            Assert.Equal(WorkflowInstanceStatus.Completed, (await f.CheckpointAsync()).Status); Assert.Equal(1, f.AfterMergeCalls);
            var stable = await f.VersionAsync(); await fresh.DriveAsync(f.Owner, f.Ct); Assert.Equal(stable, await f.VersionAsync());
            pools.Partial = false;
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await root.GetRequiredService<IDurableResourceLeaseRecovery>().ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
            Assert.Equal("Released", ConfirmationLease(await f.CheckpointAsync(), token).LeasePhase);
            Assert.Equal(2, ConfirmationLease(await f.CheckpointAsync(), token).LeaseTickets.Count);
            resume.TrySetResult(); await running.WaitAsync(f.Ct); Assert.Equal(1, f.AfterMergeCalls);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R06-live-Q-repaired-after-parent-progress", G = g, f.OwnerCalls, f.AfterMergeCalls }));
        }
        finally { resume.TrySetResult(); }
    }

    private static async Task ConfirmAcrossParentProgressAsync(Fixture f, Func<IServiceCollection> services,
        LeaseProtectionToken token, StopConfirmationId confirmation, CheckpointWrite before,
        TaskCompletionSource resume, Task running)
    {
        // Only the pool's checkpoint reader is paused. The caller and the owner both
        // use the real event store, so neither can trigger the barrier prematurely.
        var reads = 0;
        var events = new ConfirmationEventView
        {
            Inner = f.EventStore,
            AfterCheckpointRead = async ct =>
            {
                if (Interlocked.Increment(ref reads) != 1) return;
                Assert.Equal(before.StreamVersion, (await f.CheckpointAsync()).StreamVersion);
                resume.TrySetResult();
                await running.WaitAsync(ct);
                var after = await f.CheckpointAsync();
                Assert.True(after.StreamVersion.Value > before.StreamVersion.Value);
                Assert.Equal(WorkflowInstanceStatus.Completed, after.Status);
                Assert.Equal("Quarantined", ConfirmationLease(after, token).LeasePhase);
                await AssertRivalBlockedAsync(f);
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
                {
                    phase = "R06-parent-advanced-during-confirmation",
                    before = before.StreamVersion.Value, after = after.StreamVersion.Value
                }));
            }
        };
        await using var provider = ConfirmationRoot(f, services, null, events);
        await using var peer = ConfirmationRoot(f, services, provider.GetRequiredService<IResourcePoolStore>(), f.EventStore);
        var recovery = peer.GetRequiredService<IDurableResourceLeaseRecovery>();
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
        Assert.True(reads >= 2);
        var released = (await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).Value;
        Assert.Equal(confirmation, released.ConfirmationId);
        Assert.Equal(f.Original.Select(ConfirmationTicket), released.ReleasedTickets.OrderBy(row => row.PoolName).Select(ConfirmationTicket));
        var lease = ConfirmationLease(await f.CheckpointAsync(), token);
        Assert.Equal("Released", lease.LeasePhase);
        Assert.Equal(confirmation.Value, lease.AcceptedConfirmationId);
        Assert.Empty(await f.TicketsAsync(f.Owner));
        Assert.Equal(2, (await f.TicketsAsync(f.Rival)).Length);
        var version = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
        Assert.Equal(version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        var rival = f.Actor();
        for (var turn = 0; turn < 16 && (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Status != WorkflowInstanceStatus.Completed; turn++)
            await rival.Runtime.DriveAsync(f.Rival, f.Ct);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Status);
        Assert.Equal(1, f.RivalCalls);
        Assert.Empty(await f.TicketsAsync(f.Rival));
        foreach (var name in new[] { "X", "Y" })
        {
            var pool = (await f.Pools.GetPoolAsync(name, f.Ct)).Value;
            Assert.Equal(pool.Capacity, pool.AvailableCapacity);
            Assert.Empty(pool.HeldTickets);
            Assert.Empty(pool.QueuedWaiters);
        }
    }
}
