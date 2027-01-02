using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task AssertCleanReleaseAsync(Fixture f, Actor actor)
    {
        var checkpoint = await f.CheckpointAsync(); Assert.Equal(WorkflowInstanceStatus.Completed, checkpoint.Status);
        var retained = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations, row => row.ProtectionToken == f.Lease.ProtectionToken);
        Assert.True(retained.LeasePhase == "Released", "R05.CleanAdmissionReleases: acknowledged local first/retry admission cannot invent recovery ambiguity");
        AssertSameObligation(f, f.Lease, retained); Assert.Empty(await f.TicketsAsync(f.Owner));
        var released = Assert.Single((await f.HistoryAsync()).OfType<WorkflowResourcePoolReleasedEvent>());
        Assert.Equal(f.Original, released.Tickets.OrderBy(row => row.PoolName));
        Assert.Equal(0, actor.CommandRuntime.Admissions.Count);
        await f.ObserveAsync("clean-local-admission-full-lexical-release");
    }
    private static async Task CleanRetryAsync(Fixture f)
    {
        var first = f.Actor();
        // The delayed case stops at its committed retry timer, which only the clock can fire.
        var delayed = f.Schedule == Case.CleanDelayedRetry ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        if (delayed is not null)
            first.After = (cut, _) =>
            {
                if (cut.Batch.Events.OfType<WorkflowTimerScheduledEvent>().Any()) delayed.TrySetResult();
                return Task.CompletedTask;
            };
        var running = StartOwnerAsync(f, first, toCompletion: delayed is null, until: delayed?.Task);
        if (f.Schedule == Case.CleanDelayedRetry)
        {
            await running;
            var checkpoint = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            var retry = Assert.Single(envelope.Fibers, row => row.RetryAttempt == 2);
            Assert.False(retry.AttemptInFlight);
            Assert.Equal(2, retry.RetryAttempt); Assert.Equal(f.Operation, retry.LogicalOperationKey);
            var timer = Assert.Single((await f.HistoryAsync()).OfType<WorkflowTimerScheduledEvent>());
            Assert.Equal(f.Clock.Now.AddSeconds(5), timer.FireAt); Assert.Null(retry.TimeoutDeadline); Assert.Equal(timer.FireAt, retry.RetryNotBefore);
            Assert.Equal("Held", Assert.Single(envelope.OwnedObligations, row => row.ProtectionToken == f.Lease.ProtectionToken).LeasePhase);
            f.Clock.Advance(TimeSpan.FromSeconds(5));
            Assert.Equal(DurableCommandOutcome.Committed, (await first.Processor.ProcessAsync(new FireTimerCommand
            { CommandId = CommandId.New(), InstanceId = f.Owner, TimerId = timer.TimerId, RequestedAt = f.Clock.Now }, f.Ct)).Outcome);
            Assert.Single((await f.HistoryAsync()).OfType<WorkflowTimerFiredEvent>());
            var next = f.Actor(first.CommandRuntime);
            // The shared command runtime still records successful appends on the original port.
            running = CompleteAsync(f, first, f.Owner, next.Runtime.DriveAsync(f.Owner, f.Ct));
            f.Tasks.Add(running);
        }
        await AwaitSignalAsync(f, f.SecondEntered.Task, running, "R05.CleanRetryReachesOrdinal2: a definite ordinary failure admits the successful next ordinal");
        Assert.NotNull(f.FirstAuthorTask); Assert.True(f.FirstAuthorTask.IsCompleted); Assert.Equal(1, f.MaximumLive);
        var atEntry = DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload);
        var lease = Assert.Single(atEntry.OwnedObligations, row => row.ProtectionToken == f.Lease.ProtectionToken);
        Assert.Equal("Held", lease.LeasePhase); AssertSameObligation(f, f.Lease, lease);
        var attempt = Assert.Single(atEntry.Fibers, row => row.AttemptInFlight);
        Assert.Equal((f.Operation, 2, f.Clock.Now + Timeout), (attempt.LogicalOperationKey, attempt.RetryAttempt, attempt.TimeoutDeadline!.Value));
        Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
        f.SecondReturn.TrySetResult(); await running;
        var state = JsonSerializer.Deserialize<State>(DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload).StatePayload)!;
        Assert.Equal(2, state.Value); Assert.Equal(new[] { 2 }, f.Effects.Where(row => row.Phase == "performed").Select(row => row.Ordinal));
        await AssertCleanReleaseAsync(f, first);
    }
    private static async Task SharedDuplicateAsync(Fixture f)
    {
        var first = f.Actor(); var running = StartOwnerAsync(f, first, toCompletion: true);
        await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R05.DuplicateOriginalEnters");
        var w = await f.VersionAsync(); var g = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        var duplicate = f.Actor(first.CommandRuntime); var result = await duplicate.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct);
        Assert.True(result.Outcome == DurableSegmentOutcome.BudgetExhausted && !result.CommittedProgress,
            "R05.ActiveLocalOwnerDefersDuplicate: a same-runtime drive cannot quarantine or redispatch the live physical owner");
        Assert.Equal(w, await f.VersionAsync()); Assert.Equal(g, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(1, f.OwnerCalls); Assert.NotNull(f.FirstAuthorTask); Assert.False(f.FirstAuthorTask.IsCompleted);
        f.FirstReturn.TrySetResult(); await running;
        await AssertCleanReleaseAsync(f, first);
    }
    private static async Task PrepareRequiredAdmissionAsync(Fixture f, Actor actor, string suffix = "-A")
    {
        var start = await actor.Runtime.StartOrGetAsync<string, State>(f.Partition.Value + suffix, f.OwnerDefinition.DefinitionId, f.OwnerDefinition.DefinitionVersion, "owner", f.Ct);
        f.Owner = start.InstanceId;
        for (var turn = 0; turn < 20; turn++)
        {
            var checkpoint = await f.CheckpointAsync();
            if (checkpoint.LastStepPath?.EndsWith(":attempt-admission", StringComparison.Ordinal) == true) break;
            await actor.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct);
        }
        var prepared = await f.CheckpointAsync(); Assert.EndsWith(":attempt-admission", prepared.LastStepPath, StringComparison.Ordinal);
        var envelope = DurableExecutionEnvelopeV2.Deserialize(prepared.Payload);
        f.Lease = Assert.Single(envelope.OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
        f.Original = await f.TicketsAsync(f.Owner); Assert.Equal(0, f.OwnerCalls);
        var fiber = Assert.Single(envelope.Fibers, row => row.AttemptInFlight); f.Operation = fiber.LogicalOperationKey; f.Deadline1 = fiber.TimeoutDeadline!.Value;
    }
    private static async Task FinishRequiredAsync(Fixture f, Actor actor)
    {
        for (var turn = 0; turn < 20 && (await f.CheckpointAsync()).Status != WorkflowInstanceStatus.Completed; turn++)
            await actor.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct);
        await AssertCleanReleaseAsync(f, actor);
    }
    private static async Task RequiredBoundaryAsync(Fixture f)
    {
        var first = f.Actor(); await PrepareRequiredAdmissionAsync(f, first);
        var checkpoint = await f.CheckpointAsync(); var oldW = await f.VersionAsync();
        Assert.Equal(DurableCommandOutcome.Committed, (await first.Processor.ProcessAsync(new DurableYieldCommand(
            CommandId.New(), f.Owner, f.Clock.Now, "independent-same-coordinate-W-progress", DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload))
            { ExpectedStreamVersion = oldW }, f.Ct)).Outcome);
        Assert.True((await f.VersionAsync()).Value > oldW.Value);
        var next = f.Actor(first.CommandRuntime); var running = next.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct); f.Tasks.Add(running);
        await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R05.RequiredFreshDispatch: shared runtime keeps its ack across fresh contexts and unrelated native W progress");
        Assert.Equal("Held", Assert.Single(DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload).OwnedObligations, row => row.ProtectionToken == f.Lease.ProtectionToken).LeasePhase);
        f.FirstReturn.TrySetResult(); await running; await FinishRequiredAsync(f, next);
    }
    private static async Task RunnableScopeCollisionAsync(Fixture f)
    {
        var first = f.Actor(); await PrepareRequiredAdmissionAsync(f, first);
        var before = await f.CheckpointAsync(); var w = await f.VersionAsync();
        var g = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        DurableAdmissionWitnesses.Coordinate? observedCoordinate = null;
        DurableCommandRuntime.StepCancellationScope? competing = null;
        var injected = 0;
        first.CommandRuntime.Admissions.AfterInspect = (coordinate, _, observed) =>
        {
            if (observed != DurableAdmissionWitnesses.Observation.Ready || Interlocked.Exchange(ref injected, 1) != 0) return;
            observedCoordinate = coordinate;
            competing = first.CommandRuntime.TryEnterStep(f.Owner, f.Ct);
            Assert.NotNull(competing); // A real runtime scope wins after the driver's optimistic observation.
        };
        try
        {
            var duplicate = f.Actor(first.CommandRuntime);
            DurableSegmentResult? result = null;
            var error = await Record.ExceptionAsync(async () => result = await duplicate.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct));
            Assert.True(error is null && result?.Outcome == DurableSegmentOutcome.BudgetExhausted && !result.CommittedProgress,
                "R05.RunnableScopeCollisionDefers: a live runtime scope installed after Ready observation must defer without throwing or consuming admission");
            Assert.NotNull(observedCoordinate); Assert.Equal(0, f.OwnerCalls);
            Assert.Equal(w, await f.VersionAsync()); Assert.Equal(g, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.Equal(before.Payload, (await f.CheckpointAsync()).Payload);
            Assert.Equal(DurableAdmissionWitnesses.Observation.Ready, first.CommandRuntime.Admissions.Inspect(observedCoordinate.Value, w));
            Assert.True(first.CommandRuntime.HasRunningStep(f.Owner));
        }
        finally { first.CommandRuntime.Admissions.AfterInspect = null; competing?.Dispose(); }
        var next = f.Actor(first.CommandRuntime); var running = next.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct); f.Tasks.Add(running);
        await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R05.ScopeCollisionSuccessorEnters: releasing the competing scope retains the original clean admission");
        f.FirstReturn.TrySetResult(); await running; await FinishRequiredAsync(f, next);
        Assert.Equal(1, f.OwnerCalls);
    }
    private static async Task ExpiryClaimRaceAsync(Fixture f)
    {
        var first = f.Actor(); await PrepareRequiredAdmissionAsync(f, first);
        using var release = new ManualResetEventSlim(); var tagged = new AsyncLocal<bool>(); var once = 0;
        var observed = new TaskCompletionSource<(DurableAdmissionWitnesses.Coordinate Coordinate, StreamVersion W)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inspections = 0;
        first.CommandRuntime.Admissions.AfterInspect = (coordinate, w, result) =>
        {
            if (!tagged.Value) return;
            Interlocked.Increment(ref inspections);
            if (result != DurableAdmissionWitnesses.Observation.Ready || Interlocked.Exchange(ref once, 1) != 0) return;
            observed.TrySetResult((coordinate, w)); release.Wait(f.Ct);
        };
        var duplicate = f.Actor(first.CommandRuntime);
        var duplicateRun = Task.Run(async () => { tagged.Value = true; return await duplicate.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct); }, f.Ct);
        f.Tasks.Add(duplicateRun);
        try
        {
            await AwaitSignalAsync(f, observed.Task, duplicateRun, "R05.DuplicateObservedReady: the paused duplicate must positively observe the original ready coordinate");
            var before = await observed.Task; Assert.Equal(f.Owner, before.Coordinate.Instance); Assert.Equal(await f.VersionAsync(), before.W);
            var busy = await first.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct);
            Assert.Equal(DurableSegmentOutcome.BudgetExhausted, busy.Outcome);
            Assert.False(busy.CommittedProgress);
            Assert.Equal(0, f.OwnerCalls);
            await InstanceOwnerTests.ExpireOwnerAsync(f.EventStore, f.Owner, f.Ct);
            var running = first.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct); f.Tasks.Add(running);
            await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R05.OriginalClaimsBeforeDeadline: original physical task must enter while duplicate holds its old snapshot");
            Assert.NotNull(f.FirstAuthorTask); Assert.False(f.FirstAuthorTask.IsCompleted);
            var g = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
            // Reach D before the owner's timer callback is delivered. This gives
            // the stale driver the first opportunity to try an expired settlement
            // without blocking either actor inside a commit lane.
            f.Clock.TimeProvider.AdjustTime(f.Deadline1);
            Assert.False(f.TimeoutObserved.Task.IsCompleted);
            // A stale owner can lose the provider fence and retry as Busy. The
            // local claim must prevent even the first timeout proposal in that gap.
            var proposals = 0;
            first.Before = (_, _) => { Interlocked.Increment(ref proposals); return Task.CompletedTask; };
            release.Set(); var result = await duplicateRun;
            first.Before = null;
            await f.ObserveAsync("duplicate-resumed-at-D-original-physical-task-still-incomplete");
            Assert.True(result.Outcome == DurableSegmentOutcome.BudgetExhausted && !result.CommittedProgress &&
                await f.VersionAsync() == before.W && (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version == g &&
                inspections == 1 && proposals == 0 && f.OwnerCalls == 1 && !f.FirstAuthorTask.IsCompleted,
                "R05.ExpiredLocalClaimCannotCommit: stale Ready at D cannot propose timeout/retry or enter while the actual local author still owns the claim");
            Assert.Empty(f.RetryProposals);
            f.Clock.Advance(Timeout); await AwaitSignalAsync(f, f.TimeoutObserved.Task, running, "R05.OriginalDeadlineCancellation: actual original invocation sees its finite deadline");
            await QueueRivalAsync(f); f.FirstReturn.TrySetResult(); await running;
            await f.FirstAuthorTask.WaitAsync(f.Ct);
            Assert.Equal(WorkflowInstanceStatus.Failed, (await f.CheckpointAsync()).Status);
            Assert.Single((await f.HistoryAsync()).OfType<WorkflowStepFailedEvent>());
            await AssertQuarantinedAsync(f); await FinishAndConfirmAsync(f);
        }
        finally
        {
            release.Set(); f.FirstReturn.TrySetResult();
            first.CommandRuntime.Admissions.AfterInspect = null;
            try { await duplicateRun; } catch (Exception) { }
        }
    }
}
