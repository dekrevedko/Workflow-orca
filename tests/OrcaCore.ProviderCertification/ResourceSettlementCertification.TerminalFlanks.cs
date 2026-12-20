using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task ConfirmNoEntryAsync(Fixture f)
    {
        Assert.Equal(0, f.OwnerCalls); Assert.Null(f.FirstAuthorTask); Assert.Empty(f.Physical);
        await AssertQuarantinedAsync(f);
        var occurrence = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        var confirmation = StopConfirmationId.Create("observed-no-entry-" + f.Partition.Value);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, await f.Host.GetRequiredService<IDurableResourceLeaseRecovery>()
            .ConfirmProtectedWorkStoppedAsync(occurrence, confirmation, f.Ct));
        var evidence = (await f.Pools.GetReleaseEvidenceAsync(occurrence, f.Ct)).Value;
        Assert.Equal(confirmation, evidence.ConfirmationId); Assert.Equal(f.Original, evidence.ReleasedTickets.OrderBy(row => row.PoolName));
        var rival = f.Actor();
        for (var turn = 0; turn < 16 && (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Status != WorkflowInstanceStatus.Completed; turn++)
            await rival.Runtime.DriveAsync(f.Rival, f.Ct);
        Assert.Equal(1, f.RivalCalls); Assert.Equal(WorkflowInstanceStatus.Completed, (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Status);
    }
    private static async Task DirectTerminalAsync(Fixture f)
    {
        var actor = f.Actor(); await PrepareRequiredAdmissionAsync(f, actor);
        Assert.Equal(1, actor.CommandRuntime.Admissions.Count);
        var result = f.Schedule == Case.CancellationRetiresReadyAdmission
            ? await actor.Processor.ProcessAsync(new CancelWorkflowCommand { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, f.Ct)
            : await actor.Processor.ProcessAsync(new TerminateWorkflowCommand { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now }, f.Ct);
        Assert.Equal(DurableCommandOutcome.Committed, result.Outcome);
        Assert.True(actor.CommandRuntime.Admissions.Count == 0,
            "R05.TerminalCommitRetiresAdmission: acknowledged native terminal disposition must retire Ready without another driver turn");
        Assert.Equal(f.Schedule == Case.CancellationRetiresReadyAdmission ? WorkflowInstanceStatus.Cancelled : WorkflowInstanceStatus.Terminated, (await f.CheckpointAsync()).Status);
        Assert.Equal(0, f.OwnerCalls); await QueueRivalAsync(f); await ConfirmNoEntryAsync(f);
    }
    private static async Task TerminalBeforeEntryAsync(Fixture f)
    {
        var actor = f.Actor(); await PrepareRequiredAdmissionAsync(f, actor);
        using var release = new ManualResetEventSlim(); var resolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var once = 0;
        f.BeforeBodyFactory = () => { if (Interlocked.Exchange(ref once, 1) == 0) { resolved.TrySetResult(); release.Wait(f.Ct); } };
        var running = Task.Run(() => actor.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct), f.Ct); f.Tasks.Add(running);
        try
        {
            await AwaitSignalAsync(f, resolved.Task, running, "R05.PreparedEntryCut: actual DI factory must resolve after claim and before author invocation");
            Assert.Equal(0, f.OwnerCalls); Assert.Equal(1, actor.CommandRuntime.Admissions.Count);
            var checkpoint = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            var commandAt = f.Clock.Now;
            var completed = envelope with
            {
                Fibers = envelope.Fibers.Select(row => row with { Phase = DurableFiberPhase.Completed, AttemptInFlight = false, TimeoutDeadline = null }).ToArray(),
                OwnedObligations = envelope.OwnedObligations.Select(row => row with { LeasePhase = "Quarantined", LeaseQuarantinedAt = commandAt }).ToArray()
            };
            var other = f.Actor(); var command = CommandId.New();
            var oldW = await f.VersionAsync();
            var competing = new DurableCompleteCommand(command, f.Owner, commandAt,
                "other-root-terminal-wins", completed) { ExpectedStreamVersion = oldW };
            // The competing root cannot win while the old reader still has a grant.
            // Expire the provider epoch only. Keep the step clock and stream fixed.
            Assert.Equal(DurableCommandOutcome.Conflict, (await other.Processor.ProcessAsync(competing, f.Ct)).Outcome);
            Assert.Equal(oldW, await f.VersionAsync());
            await InstanceOwnerTests.ExpireOwnerAsync(f.EventStore, f.Owner, f.Ct);
            Assert.Equal(commandAt, f.Clock.Now);
            Assert.Equal(DurableCommandOutcome.Committed, (await other.Processor.ProcessAsync(competing, f.Ct)).Outcome);
            var wonW = await f.VersionAsync(); var wonG = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
            Assert.Equal(1, actor.CommandRuntime.Admissions.Count); // The OTHER root did not clear this local handle.
            release.Set();
            await Task.WhenAny(running, f.FirstEntered.Task).WaitAsync(f.Ct);
            Assert.False(f.FirstEntered.Task.IsCompleted, "R05.TerminalWinnerPreventsPreparedEntry: the stale body actually entered.");
            await running;
            await f.ObserveAsync("other-root-terminal-wins-during-actual-step-factory");
            Assert.True(f.OwnerCalls == 0 && f.FirstAuthorTask is null && await f.VersionAsync() == wonW &&
                (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version == wonG,
                "R05.TerminalWinnerPreventsPreparedEntry: final native ownership revalidation must reject an already-prepared stale physical invocation");
            Assert.Equal(0, actor.CommandRuntime.Admissions.Count);
            Assert.Equal(command, Assert.Single((await f.HistoryAsync()).OfType<WorkflowCompletedEvent>()).CommandId);
            Assert.DoesNotContain(await f.HistoryAsync(), row => row is WorkflowStepFailedEvent);
            f.BeforeBodyFactory = null; await QueueRivalAsync(f); await ConfirmNoEntryAsync(f);
        }
        finally
        {
            // Even an earlier assertion may fail before the competing commit. Do
            // not mask it by waiting forever for the deliberately blocked body.
            release.Set();
            f.FirstReturn.TrySetResult();
            f.BeforeBodyFactory = null;
            try { await running; } catch (Exception) { }
        }
    }
}
