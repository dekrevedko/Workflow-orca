using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task ThrottleExpiryAsync(Fixture f)
    {
        var actor = f.Actor(); var ownerRun = StartOwnerAsync(f, actor);
        await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), ownerRun, "R05.ThrottleOriginalEntry: real A body must own the configured physical permit");
        Assert.Equal(1, Assert.Single(actor.Definitions.StepThrottleSnapshots).ActiveSlots);
        var blocked = new TaskCompletionSource<NativeCut>(TaskCreationOptions.RunContinuationsAsynchronously);
        var granted = new TaskCompletionSource<NativeCut>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeGrant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); f.Finally.Add(() => resumeGrant.TrySetResult());
        actor.After = async (cut, ct) =>
        {
            if (cut.Batch.Checkpoint is not { } cp || cp.InstanceId.Equals(f.Owner)) return;
            if (cp.LastStepPath?.EndsWith(":step-throttle-wait", StringComparison.Ordinal) == true) blocked.TrySetResult(cut);
            if (cp.LastStepPath?.EndsWith(":step-throttle-granted", StringComparison.Ordinal) == true && f.Schedule is Case.TransferredThrottleExpiresBeforeEntry or Case.TransferredThrottleTerminatedBeforeEntry && granted.TrySetResult(cut))
                await resumeGrant.Task.WaitAsync(ct);
        };
        var targetRun = actor.Runtime.StartOrGetAsync<string, State>(f.Partition.Value + "-throttle-target", f.RivalDefinition.DefinitionId, f.RivalDefinition.DefinitionVersion, "target", f.Ct); f.Tasks.Add(targetRun);
        await AwaitSignalAsync(f, blocked.Task, targetRun, "R05.ThrottleTargetBlocked: target must commit its original attempt then block on actual physical capacity");
        var cut = await blocked.Task; var target = cut.Batch.Checkpoint!.InstanceId;
        var admitted = DurableExecutionEnvelopeV2.Deserialize(cut.Batch.Checkpoint.Payload);
        var targetLease = Assert.Single(admitted.OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
        var targetFiber = Assert.Single(admitted.Fibers, row => row.AttemptInFlight);
        Assert.Equal("Held", targetLease.LeasePhase); Assert.Equal(1, targetFiber.RetryAttempt); Assert.Equal(f.Clock.Now + Timeout, targetFiber.TimeoutDeadline);
        var targetTickets = (await f.Pools.ListPoolsAsync(f.Ct)).SelectMany(pool => pool.HeldTickets).Where(row => row.HolderInstanceId.Equals(target)).OrderBy(row => row.PoolName).ToArray();
        Assert.Equal(new[] { ("X",1), ("Y",2) }, targetTickets.Select(row => (row.PoolName, row.Count)));
        Assert.NotEqual(targetTickets[0].ProviderGeneration, targetTickets[1].ProviderGeneration);
        while (Assert.Single(actor.Definitions.StepThrottleSnapshots).WaitDepth == 0)
        {
            if (targetRun.IsCompleted) { await targetRun; Assert.Fail("R05.ActualThrottleWait: target must actually wait for the occupied coordinator"); }
            await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, f.Ct);
        }
        Assert.Equal(0, f.RivalCalls); Assert.NotNull(f.FirstAuthorTask); Assert.False(f.FirstAuthorTask.IsCompleted);
        await RecordAsync("target-actually-waiting-A-physical-task-active");
        if (f.Schedule is Case.TransferredThrottleExpiresBeforeEntry or Case.TransferredThrottleTerminatedBeforeEntry)
        {
            f.FirstReturn.TrySetResult(); await ownerRun;
            await AwaitSignalAsync(f, granted.Task, targetRun, "R05.ActualTransferredPermit: target must take a real permit and commit its granted native W before D");
            var actualGrant = await granted.Task; Assert.True(actualGrant.W > cut.W);
            Assert.Equal(1, Assert.Single(actor.Definitions.StepThrottleSnapshots).ActiveSlots);
            var atGrant = DurableExecutionEnvelopeV2.Deserialize((await f.EventStore.LoadCheckpointAsync(target, f.Ct)).Value.Payload);
            var original = Assert.Single(atGrant.Fibers, row => row.AttemptInFlight);
            Assert.Equal((targetFiber.LogicalOperationKey, 1, targetFiber.TimeoutDeadline), (original.LogicalOperationKey, original.RetryAttempt, original.TimeoutDeadline));
        }
        if (f.Schedule == Case.TransferredThrottleTerminatedBeforeEntry)
        {
            var other = f.Actor();
            Assert.Equal(DurableCommandOutcome.Committed, (await other.Processor.ProcessAsync(new TerminateWorkflowCommand
            { CommandId = CommandId.New(), InstanceId = target, RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
        }
        else f.Clock.Advance(Timeout);
        resumeGrant.TrySetResult(); await targetRun;
        var expired = (await f.EventStore.LoadCheckpointAsync(target, f.Ct)).Value;
        Assert.Equal(f.Schedule == Case.TransferredThrottleTerminatedBeforeEntry ? WorkflowInstanceStatus.Terminated : WorkflowInstanceStatus.Failed, expired.Status);
        var failed = DurableExecutionEnvelopeV2.Deserialize(expired.Payload);
        var failedFiber = Assert.Single(failed.Fibers, row => row.LogicalOperationKey == targetFiber.LogicalOperationKey);
        if (f.Schedule != Case.TransferredThrottleTerminatedBeforeEntry) Assert.Equal("WF-STEP-TIMEOUT", failedFiber.Failure!.Code);
        Assert.Equal((targetFiber.LogicalOperationKey, 1, targetFiber.TimeoutDeadline), (failedFiber.LogicalOperationKey, failedFiber.RetryAttempt, failedFiber.TimeoutDeadline));
        var quarantined = Assert.Single(failed.OwnedObligations, row => row.ProtectionToken == targetLease.ProtectionToken);
        Assert.Equal("Quarantined", quarantined.LeasePhase); AssertSameObligation(f, targetLease, quarantined);
        Assert.Equal(targetTickets, (await f.Pools.ListPoolsAsync(f.Ct)).SelectMany(pool => pool.HeldTickets).Where(row => row.HolderInstanceId.Equals(target)).OrderBy(row => row.PoolName));
        Assert.DoesNotContain(f.Physical, row => row.Instance == target.ToString()); Assert.Equal(0, f.RivalCalls);
        var afterExpiry = Assert.Single(actor.Definitions.StepThrottleSnapshots);
        await RecordAsync("target-expired-before-author-entry");
        if (f.Schedule == Case.BlockedThrottleExpiresBeforePhysicalReturn)
        {
            Assert.True(!f.FirstAuthorTask.IsCompleted && afterExpiry.ActiveSlots == 1 && afterExpiry.WaitDepth == 0,
                "R05.BlockedExpiryDoesNotAwaitPermit: target expiry must commit while A still owns its physical permit");
            f.FirstReturn.TrySetResult(); await ownerRun;
            Assert.Equal(WorkflowInstanceStatus.Failed, (await f.CheckpointAsync()).Status);
            Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, await f.Host.GetRequiredService<IDurableResourceLeaseRecovery>()
                .ConfirmProtectedWorkStoppedAsync(LeaseProtectionToken.Parse(f.Lease.ProtectionToken!), StopConfirmationId.Create("joined-A-" + f.Partition.Value), f.Ct));
        }
        else
        {
            Assert.True(afterExpiry.ActiveSlots == 0 && afterExpiry.WaitDepth == 0,
                "R05.ExpiredOrTerminalGrantedPermitReturned: a transferred permit must be disposed on every segment exit before a successor needs it");
            Assert.Equal(WorkflowInstanceStatus.Completed, (await f.CheckpointAsync()).Status);
        }
        var successor = await actor.Runtime.StartOrGetAsync<string, State>(f.Partition.Value + "-throttle-successor", f.RivalDefinition.DefinitionId, f.RivalDefinition.DefinitionVersion, "successor", f.Ct);
        Assert.Equal(1, f.RivalCalls); Assert.Equal(WorkflowInstanceStatus.Completed, (await f.EventStore.LoadCheckpointAsync(successor.InstanceId, f.Ct)).Value.Status);
        var entered = Assert.Single(f.Physical, row => row.Kind == "rival-entry"); Assert.Equal(successor.InstanceId.ToString(), entered.Instance);
        Assert.NotEqual(targetLease.ProtectionToken, entered.Token); Assert.NotEqual(targetFiber.LogicalOperationKey, entered.Operation);
        Assert.Single(f.Physical, row => row.Kind == "rival-return" && row.Instance == successor.InstanceId.ToString());
        var targetToken = LeaseProtectionToken.Parse(targetLease.ProtectionToken!); var targetStop = StopConfirmationId.Create("observed-no-target-entry-" + f.Partition.Value);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, await f.Host.GetRequiredService<IDurableResourceLeaseRecovery>().ConfirmProtectedWorkStoppedAsync(targetToken, targetStop, f.Ct));
        Assert.Equal(targetTickets, (await f.Pools.GetReleaseEvidenceAsync(targetToken, f.Ct)).Value.ReleasedTickets.OrderBy(row => row.PoolName));
        Assert.Equal(0, Assert.Single(actor.Definitions.StepThrottleSnapshots).ActiveSlots); Assert.Equal(0, actor.CommandRuntime.Admissions.Count);
        Assert.Empty((await f.Pools.ListPoolsAsync(f.Ct)).SelectMany(pool => pool.HeldTickets));
        await RecordAsync("successor-actually-entered-returned-and-all-groups-settled");
        async Task RecordAsync(string phase)
        {
            var checkpoint = (await f.EventStore.LoadCheckpointAsync(target, f.Ct)).Value; var g = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            var snapshot = Assert.Single(actor.Definitions.StepThrottleSnapshots);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase, owner = f.Owner.ToString(), target = target.ToString(),
                targetWorkflow = Encoding.UTF8.GetString(checkpoint.Payload), targetW = (await new DurableAggregateLoader(f.EventStore).LoadAsync(target, f.Ct)).StreamVersion.Value,
                G = g.Version, governance = Encoding.UTF8.GetString(g.Record!.Payload.Span), physical = f.Physical.ToArray(),
                throttle = new { stepType = snapshot.StepType.FullName, snapshot.ConfiguredLimit, snapshot.ActiveSlots, snapshot.WaitDepth, snapshot.Cancellations }, firstPhysicalTaskCompleted = f.FirstAuthorTask.IsCompleted }));
        }
    }
}
