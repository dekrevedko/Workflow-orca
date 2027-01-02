using System.Collections;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.Hosting.ResourceLeases;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static Task StartOwnerAsync(Fixture f, Actor actor, bool toCompletion = false, Task? until = null)
    {
        var key = f.Partition.Value + "-A";
        Task run = toCompletion || until is not null
            ? StartAndCompleteAsync(f, actor, key, f.OwnerDefinition, "owner", until)
            : actor.Runtime.StartOrGetAsync<string, State>(key, f.OwnerDefinition.DefinitionId, f.OwnerDefinition.DefinitionVersion, "owner", f.Ct);
        f.Tasks.Add(run); return run;
    }

    private static async Task<InstanceId> StartAndCompleteAsync(Fixture f, Actor actor, string key,
        DurableWorkflowDefinition<string> definition, string input, Task? until = null)
    {
        var instance = (await ProtectedLeaseVisits.StartAsync(actor.Processor, actor.Runtime, key,
            definition.DefinitionId, definition.DefinitionVersion, input, f.Clock.Now, f.Ct)).InstanceId!;
        await CompleteAsync(f, actor, instance, actor.Runtime.DriveAsync(instance, f.Ct), until);
        return instance;
    }

    private static async Task CompleteAsync(Fixture f, Actor actor, InstanceId instance, Task<DurableSegmentResult> visit, Task? until = null)
    {
        // A slow physical return or a stalled host can consume the visit before the next
        // step enters. Monitor the whole sequence of evidenced visits at each barrier.
        // A caller that hands the workflow to another host stops at its own barrier.
        var first = await visit;
        if (until?.IsCompleted == true || await StatusAsync() == WorkflowInstanceStatus.Completed) return;
        var result = await ProtectedLeaseVisits.DriveAsync(actor.Runtime, instance, f.OutboxStore,
            () => actor.Cuts.Last(cut => cut.Batch.StreamId.InstanceId.Equals(instance)).Batch, f.Ct,
            until: () => until?.IsCompleted == true, prior: first);
        if (until?.IsCompleted == true) return;
        Assert.True(result.Outcome == DurableSegmentOutcome.Terminal, $"Unfinished visit: {result}");
        Assert.Equal(WorkflowInstanceStatus.Completed, await StatusAsync());

        async Task<WorkflowInstanceStatus?> StatusAsync() =>
            await f.EventStore.LoadCheckpointAsync(instance, f.Ct) is { HasValue: true } saved ? saved.Value.Status : null;
    }

    private static async Task AwaitSignalAsync(Fixture f, Task signal, Task running, string oracle)
    {
        if (await Task.WhenAny(signal, running).WaitAsync(f.Ct) == running && !signal.IsCompleted)
        { await running; if (f.Owner is not null) await f.ObserveAsync("premature-native-return-" + oracle); Assert.Fail(oracle); }
        await signal.WaitAsync(f.Ct);
    }
    private static async Task QueueRivalAsync(Fixture f)
    {
        var actor = f.Actor();
        var start = await actor.Runtime.StartOrGetAsync<string, State>(f.Partition.Value + "-B", f.RivalDefinition.DefinitionId, f.RivalDefinition.DefinitionVersion, "rival", f.Ct);
        f.Rival = start.InstanceId;
        var checkpoint = (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value;
        for (var turn = 0; turn < 16; turn++)
        {
            if (DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations.Any(row => row.LeasePhase == "Queued") &&
                (await f.Pools.GetPoolAsync("X", f.Ct)).Value.QueuedWaiters.Any(row => row.HolderInstanceId.Equals(f.Rival))) break;
            await actor.Runtime.DriveAsync(f.Rival, f.Ct); checkpoint = (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value;
        }
        Assert.Equal("Queued", Assert.Single(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource).LeasePhase);
        await AssertRivalBlockedAsync(f);
    }
    private static async Task AssertRivalBlockedAsync(Fixture f)
    {
        Assert.Equal(0, f.RivalCalls);
        foreach (var name in new[] { "X", "Y" })
        {
            var pool = (await f.Pools.GetPoolAsync(name, f.Ct)).Value;
            Assert.Equal(0, pool.AvailableCapacity);
            Assert.Contains(pool.QueuedWaiters, row => row.HolderInstanceId.Equals(f.Rival));
        }
        Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
    }
    private static async Task RetryAsync(Fixture f)
    {
        var actor = f.Actor(); var running = StartOwnerAsync(f, actor, toCompletion: true);
        await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R05.FirstPhysicalEntry: actual first leased author task must enter");
        Assert.NotNull(f.FirstAuthorTask); Assert.False(f.FirstAuthorTask.IsCompleted);
        Assert.Equal(f.Clock.Now + Timeout, f.Deadline1);
        await f.ObserveAsync("ordinal1-live-before-timeout");
        f.Clock.Advance(Timeout);
        await AwaitSignalAsync(f, f.TimeoutObserved.Task, running, "R05.TimeoutCancellation: the finite timer must actually cancel the first invocation");
        await QueueRivalAsync(f); await f.ObserveAsync("timeout-cancellation-with-real-queued-rival");
        Assert.True(f.RetryProposals.IsEmpty,
            "R05.ReturnBeforeRetryProposal: no retry proposal may reach storage while the first author is blocked");
        f.FirstReturn.TrySetResult();
        await AwaitSignalAsync(f, f.SecondEntered.Task, running, "R05.RetryReachesOrdinal2: policy ordinal2 must enter after first return");
        Assert.True(f.FirstAuthorTask.IsCompleted && f.MaximumLive == 1,
            "R05.NoPhysicalOverlap: leased ordinal2 cannot overlap the token-ignoring first author task");
        Assert.NotEmpty(f.RetryProposals);
        Assert.True(f.RetryProposals.All(row => row.Returned), "R05.ReturnBeforeRetryProposal: every real retry proposal must follow physical Task completion");
        var firstExit = Assert.Single(f.Physical, row => row.Kind == "physical-finally" && row.Ordinal == 1);
        var secondEntry = Assert.Single(f.Physical, row => row.Kind == "entry" && row.Ordinal == 2);
        Assert.True(firstExit.Order < secondEntry.Order && f.RetryProposals.All(row => firstExit.Order < row.Order));
        var checkpoint = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var lease = Assert.Single(envelope.OwnedObligations, row => row.ProtectionToken == f.Lease.ProtectionToken);
        Assert.True(lease.LeasePhase == "AmbiguousHeld", "R05.TimeoutAmbiguitySurvivesRetry: a physically joined retry preserves the earlier timeout ambiguity");
        AssertSameObligation(f, f.Lease, lease);
        var attempt = Assert.Single(envelope.Fibers, row => row.AttemptInFlight);
        Assert.Equal(f.Operation, attempt.LogicalOperationKey); Assert.Equal(2, attempt.RetryAttempt); Assert.Equal(f.Clock.Now + Timeout, attempt.TimeoutDeadline);
        Assert.Equal(f.Original, await f.TicketsAsync(f.Owner)); await AssertRivalBlockedAsync(f);
        await f.ObserveAsync("ordinal2-live-after-physical-join");
        f.SecondReturn.TrySetResult(); await running;
        Assert.Equal(2, f.OwnerCalls); Assert.Equal(0, f.LiveCalls);
        var finalState = JsonSerializer.Deserialize<State>(DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload).StatePayload)!;
        Assert.Equal(2, finalState.Value); // Late ordinal1 mutation9999 cannot publish.
        await AssertQuarantinedAsync(f); await FinishAndConfirmAsync(f);
    }
    private static async Task FailedBranchAsync(Fixture f)
    {
        var actor = f.Actor(); var failed = new TaskCompletionSource<NativeCut>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); f.Finally.Add(() => resume.TrySetResult());
        actor.After = async (cut, ct) =>
        {
            if (f.Lease is null || cut.Batch.Checkpoint is not { } checkpoint) return;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            // Select the observed child failure independently of desired ownership retention.
            if (envelope.Fibers.Any(row => row.FiberId == f.Lease.FiberId && row.Phase == DurableFiberPhase.Failed) && failed.TrySetResult(cut))
                await resume.Task.WaitAsync(ct);
        };
        var eligiblePrepared = 0;
        if (f.Schedule == Case.MixedFailedOwnerTerminalCleanup)
            actor.Before = async (batch, _) =>
            {
                if (batch.Checkpoint?.LastStepPath?.EndsWith(":attempt-admission", StringComparison.Ordinal) != true || Interlocked.Exchange(ref eligiblePrepared, 1) != 0) return;
                // A real independent kernel holder commits before the first admission CAS.
                // Its root-fiber ownership is eligible for terminal cleanup; the child XY group is not.
                var envelope = DurableExecutionEnvelopeV2.Deserialize(batch.Checkpoint.Payload);
                var eligible = new DurableCommandProcessor(f.EventStore, f.Pools);
                Assert.Equal(DurableCommandOutcome.Committed, (await eligible.ProcessAsync(new AcquireResourcePoolCommand
                { CommandId = CommandId.New(), InstanceId = f.Owner, RequestedAt = f.Clock.Now, HolderKey = "independent-eligible-terminal",
                    Requirements = [new("Z", 1)], FiberId = new FiberId(envelope.RootFiberId), ExpectedStreamVersion = await f.VersionAsync(),
                    Envelope = DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload) }, f.Ct)).Outcome);
                f.EligibleTerminalTickets = (await f.Pools.GetPoolAsync("Z", f.Ct)).Value.HeldTickets.ToArray();
                var ticket = Assert.Single(f.EligibleTerminalTickets); Assert.Equal(f.Owner, ticket.HolderInstanceId);
                Assert.Equal("independent-eligible-terminal", ticket.HolderKey); Assert.Equal(0, (await f.Pools.GetPoolAsync("Z", f.Ct)).Value.AvailableCapacity);
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "independent-eligible-holder-before-admission-cas", tickets = f.EligibleTerminalTickets }));
            };
        var running = StartOwnerAsync(f, actor, toCompletion: true);
        await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R05.ChildPhysicalEntry: the protected child must actually run");
        f.Clock.Advance(Timeout); await AwaitSignalAsync(f, f.TimeoutObserved.Task, running, "R05.ChildTimeout: timeout cancellation must occur");
        await QueueRivalAsync(f); f.FirstReturn.TrySetResult();
        await AwaitSignalAsync(f, failed.Task, running, "R05.ChildFailureCut: a real failed-child checkpoint must commit");
        var cut = await failed.Task;
        var checkpoint = await f.CheckpointAsync(); var envelopeAtFailure = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var obligation = envelopeAtFailure.OwnedObligations.SingleOrDefault(row => row.ProtectionToken == f.Lease.ProtectionToken);
        await f.ObserveAsync("failed-child-native-W-before-ack-and-parent-merge");
        Assert.Equal(cut.W, (await f.VersionAsync()).Value); Assert.Equal(0, f.MergeCalls); Assert.Equal(0, f.AfterMergeCalls);
        var failedAtCut = Assert.Single(envelopeAtFailure.Fibers, row => row.FiberId == f.Lease.FiberId);
        Assert.Equal(DurableFiberPhase.Failed, failedAtCut.Phase);
        Assert.Equal(f.Operation, failedAtCut.LogicalOperationKey); Assert.Equal(1, failedAtCut.RetryAttempt);
        Assert.Equal("WF-STEP-TIMEOUT", failedAtCut.Failure!.Code);
        Assert.Equal(f.Original, await f.TicketsAsync(f.Owner)); await AssertRivalBlockedAsync(f);
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "failure-native-journal",
            releases = (await f.HistoryAsync()).OfType<WorkflowResourcePoolReleasedEvent>().ToArray(), cutBatch = cut.Batch }));
        Assert.True(obligation?.LeasePhase == "Quarantined",
            "R05.ChildFailureOwnsQuarantine: the failed child and detached complete obligation must share one native W commit");
        AssertSameObligation(f, f.Lease, Assert.IsType<DurableOwnedObligationState>(obligation));
        Assert.Equal(cut.W, (await f.VersionAsync()).Value); Assert.Equal(0, f.MergeCalls); Assert.Equal(0, f.AfterMergeCalls);
        var failedFiber = Assert.Single(envelopeAtFailure.Fibers, row => row.FiberId == f.Lease.FiberId);
        Assert.Equal(DurableFiberPhase.Failed, failedFiber.Phase);
        Assert.Contains("WF-STEP-TIMEOUT", JsonSerializer.Serialize(failedFiber));
        Assert.Equal(f.Original, await f.TicketsAsync(f.Owner)); await AssertRivalBlockedAsync(f);
        Assert.False((await f.Pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(f.Lease.ProtectionToken!), f.Ct)).HasValue);
        Assert.DoesNotContain(await f.HistoryAsync(), row => row is WorkflowResourcePoolReleasedEvent released && released.HolderKey == f.Lease.HolderKey);
        resume.TrySetResult(); await running;
        if (f.Schedule == Case.MixedFailedOwnerTerminalCleanup)
        {
            var eligibleRelease = (await f.HistoryAsync()).OfType<WorkflowResourcePoolReleasedEvent>().Where(row => row.HolderKey == "independent-eligible-terminal").ToArray();
            Assert.True((await f.Pools.GetPoolAsync("Z", f.Ct)).Value.AvailableCapacity == 1 && eligibleRelease.Length == 1,
                "R05.QuarantineDoesNotPreserveUnrelatedHolder: terminal parent retains only the quarantined child group and releases its independent eligible holder");
            Assert.Equal(f.EligibleTerminalTickets, eligibleRelease[0].Tickets);
            Assert.DoesNotContain((await f.CheckpointAsync()).RuntimeState.ActiveResourceTickets, row => row.HolderKey == "independent-eligible-terminal");
        }
        var merge = Assert.Single(actor.Cuts, row => row.Batch.Checkpoint?.LastStepPath?.EndsWith(":merge", StringComparison.Ordinal) == true);
        Assert.True(merge.W > cut.W); Assert.NotEqual(cut.Batch.Events.Last().CommandId, merge.Batch.Events.Last().CommandId);
        var atMerge = DurableExecutionEnvelopeV2.Deserialize(merge.Batch.Checkpoint!.Payload);
        var mergedState = JsonSerializer.Deserialize<State>(atMerge.StatePayload)!;
        Assert.Equal(new[] { "failed:failure:WF-STEP-TIMEOUT", "sibling:success:ok" }, mergedState.Outcomes);
        Assert.False(mergedState.AfterMerge); // This persisted parent marker precedes the following user step.
        var mergedLease = Assert.Single(atMerge.OwnedObligations, row => row.ProtectionToken == f.Lease.ProtectionToken);
        Assert.Equal("Quarantined", mergedLease.LeasePhase); Assert.Null(mergedLease.AcceptedConfirmationId); AssertSameObligation(f, f.Lease, mergedLease);
        var final = await f.CheckpointAsync(); Assert.Equal(WorkflowInstanceStatus.Completed, final.Status);
        var state = JsonSerializer.Deserialize<State>(DurableExecutionEnvelopeV2.Deserialize(final.Payload).StatePayload)!;
        Assert.Equal(new[] { "failed:failure:WF-STEP-TIMEOUT", "sibling:success:ok" }, state.Outcomes);
        Assert.True(state.AfterMerge); Assert.Equal(1, f.MergeCalls); Assert.Equal(1, f.AfterMergeCalls);
        await AssertQuarantinedAsync(f);
        // A failed branch may publish quarantine while its timed-out body is still returning.
        // The confirmer must join that exact task before attesting that physical work stopped.
        Assert.NotNull(f.FirstAuthorTask);
        await f.FirstAuthorTask.WaitAsync(f.Ct);
        await FinishAndConfirmAsync(f);
    }

    private static async Task LexicalAsync(Fixture f)
    {
        var actor = f.Actor(); NativeCut? admission = null;
        actor.After = (cut, _) =>
        {
            if (cut.Batch.Checkpoint?.LastStepPath?.EndsWith(":attempt-admission", StringComparison.Ordinal) == true)
            { admission = cut; throw new Cut(); }
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<Cut>(() => StartOwnerAsync(f, actor)); Assert.NotNull(admission);
        var checkpoint = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        f.Lease = Assert.Single(envelope.OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource); f.Original = await f.TicketsAsync(f.Owner);
        Assert.Equal(0, f.OwnerCalls); Assert.Single(envelope.Fibers, row => row.AttemptInFlight);
        // Test-only inspection of the actual compiled definition: no new friend assembly or guessed path.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var definition = f.OwnerDefinition.GetType().GetProperty("RuntimeDefinition", flags)!.GetValue(f.OwnerDefinition)!;
        var plan = definition.GetType().GetProperty("CompiledPlan", flags)!.GetValue(definition)!;
        var instructions = ((IEnumerable)plan.GetType().GetProperty("Instructions", flags)!.GetValue(plan)!).Cast<object>();
        var acquisitions = instructions.Where(row => row.GetType().GetProperty("StaticLeaseRequest", flags)!.GetValue(row) is not null)
            .Select(row => (string)row.GetType().GetProperty("Path", flags)!.GetValue(row)!).ToArray();
        Assert.Equal(2, acquisitions.Length); Assert.Contains(f.Lease.AuthoredPath, acquisitions);
        var otherPath = Assert.Single(acquisitions, row => row != f.Lease.AuthoredPath);
        var modified = envelope with { OwnedObligations = envelope.OwnedObligations.Select(row => row.ObligationId == f.Lease.ObligationId ? row with { AuthoredPath = otherPath } : row).ToArray() };
        var command = CommandId.New(); var expectedPreparationW = await f.VersionAsync();
        var prepared = await InstanceOwnerTests.AppendProtectedFixtureAsync(f.EventStore, new ProviderCommitBatch
        {
            StreamId = new(f.Owner), ExpectedVersion = expectedPreparationW,
            Events = [new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = f.Owner,
                CommandId = command, CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
            Checkpoint = checkpoint with { Payload = modified.Serialize(), StreamVersion = new(expectedPreparationW.Value + 1) }
        }, f.Ct);
        Assert.True(prepared.IsSuccess); await f.ObserveAsync("historical-authored-path-only-preparation");
        var preparedW = await f.VersionAsync(); var preparedPayload = (await f.CheckpointAsync()).Payload;
        var originalAttempt = Assert.Single(modified.Fibers, row => row.AttemptInFlight);
        var beforeG = (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version;
        var recovery = f.Actor(); await recovery.Runtime.DriveAsync(f.Owner, f.Ct);
        Assert.True(f.OwnerCalls == 0, "R05.LexicalOwnerDenied: a real same-fiber receipt for another authored acquisition cannot authorize this step");
        var aggregate = await new DurableAggregateLoader(f.EventStore).LoadAsync(f.Owner, f.Ct);
        Assert.Equal(DurableParkReason.Poison, aggregate.ParkReason);
        var parked = await f.CheckpointAsync(); var parkedW = await f.VersionAsync();
        var park = Assert.Single((await f.HistoryAsync()).OfType<WorkflowParkedEvent>());
        Assert.Equal(preparedW, park.PositionStreamVersion); Assert.Equal(preparedPayload, parked.Payload);
        var parkedAttempt = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(parked.Payload).Fibers, row => row.AttemptInFlight);
        Assert.Equal((originalAttempt.LogicalOperationKey, originalAttempt.RetryAttempt, originalAttempt.TimeoutDeadline),
            (parkedAttempt.LogicalOperationKey, parkedAttempt.RetryAttempt, parkedAttempt.TimeoutDeadline));
        await recovery.Runtime.DriveAsync(f.Owner, f.Ct);
        Assert.Equal(parkedW, await f.VersionAsync()); Assert.Equal(parked.Payload, (await f.CheckpointAsync()).Payload);
        Assert.Equal(beforeG, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
        Assert.DoesNotContain(recovery.Cuts, row => row.Batch.Checkpoint?.LastStepPath?.EndsWith(":attempt-admission", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(await f.HistoryAsync(), row => row is WorkflowResourcePoolReleasedEvent);
        await QueueRivalAsync(f); await f.ObserveAsync("stable-lexical-poison-with-complete-retained-group");
    }
    private static void AssertSameObligation(Fixture f, DurableOwnedObligationState original, DurableOwnedObligationState actual)
    {
        var at = original.LeaseQuarantinedAt;
        if (original.LeasePhase != "Quarantined")
        {
            var observed = f.QuarantineEntries.TryGetValue(original.ProtectionToken!, out var entry);
            if (actual.LeasePhase == "Quarantined") Assert.True(observed, "R07.NewQuarantineRequiresNativeEntryWitness:");
            if (observed) at = entry.At;
        }
        // New dispatch observations are append-only. The post-join dependency
        // may move to the parent without changing the original ticket owner.
        var history = original.ProtectedEffects?.Observations ?? [];
        var observedEffects = actual.ProtectedEffects?.Observations ?? [];
        Assert.Equal(history, observedEffects.Take(history.Length));
        Assert.Equal(observedEffects.Length, observedEffects.Select(o => o.Dispatch.DispatchId).Distinct().Count());
        Assert.All(observedEffects, observation =>
        {
            Assert.NotEqual(Guid.Empty, observation.Dispatch.Correlation);
            Assert.NotEqual(Guid.Empty, observation.Dispatch.DispatchId);
            Assert.True(observation.Dispatch.Ordinal > 0);
        });
        if (actual.DependentFiberId is not null)
        {
            Assert.Equal("Quarantined", actual.LeasePhase);
            Assert.False(string.IsNullOrWhiteSpace(actual.DependentFiberId));
            if (actual.DependentFiberId == original.FiberId) Assert.Equal(original.ScopeId, actual.DependentScopeId);
        }
        Assert.Equal(JsonSerializer.Serialize(original with
        {
            LeasePhase = actual.LeasePhase, LeaseQuarantinedAt = at, ProtectedEffects = actual.ProtectedEffects,
            DependentFiberId = actual.DependentFiberId, DependentScopeId = actual.DependentScopeId
        }), JsonSerializer.Serialize(actual));
    }
    private static async Task AssertQuarantinedAsync(Fixture f)
    {
        var diagnostic = await f.Host.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(LeaseProtectionToken.Parse(f.Lease.ProtectionToken!), f.Ct);
        Assert.True(diagnostic?.Status == DurableResourceLeaseObligationStatus.Quarantined,
            "R05.QuarantineRetainsFullGroup: success or failure cannot erase earlier lease ambiguity");
        Assert.Equal(f.Original.Select(row => row.TicketId.ToString("N")), diagnostic.Tickets.OrderBy(row => row.Pool.Value).Select(row => row.TicketId));
        var retained = Assert.Single(DurableExecutionEnvelopeV2.Deserialize((await f.CheckpointAsync()).Payload).OwnedObligations, row => row.ProtectionToken == f.Lease.ProtectionToken);
        Assert.Equal("Quarantined", retained.LeasePhase); Assert.Null(retained.AcceptedConfirmationId); AssertSameObligation(f, f.Lease, retained);
        await AssertRivalBlockedAsync(f);
        Assert.False((await f.Pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(f.Lease.ProtectionToken!), f.Ct)).HasValue);
        Assert.DoesNotContain(await f.HistoryAsync(), row => row is WorkflowResourcePoolReleasedEvent released && released.HolderKey == f.Lease.HolderKey);
        await f.ObserveAsync("complete-group-quarantined-before-trusted-stop");
    }
    private static async Task FinishAndConfirmAsync(Fixture f)
    {
        Assert.NotNull(f.FirstAuthorTask); Assert.True(f.FirstAuthorTask.IsCompleted); Assert.Equal(0, f.LiveCalls);
        var expectedOrdinals = f.Schedule == Case.LeasedRetryWaitsForPhysicalReturn ? new[] { 1, 2 } : new[] { 1 };
        Assert.Equal(expectedOrdinals, f.Effects.Where(row => row.Phase == "performed").Select(row => row.Ordinal));
        Assert.Equal(expectedOrdinals, f.Effects.Where(row => row.Phase == "finished").Select(row => row.Ordinal));
        Assert.All(f.Effects, row => { Assert.Equal(f.Operation, row.Operation); Assert.Equal(f.Lease.ProtectionToken, row.Token); });
        if (f.Schedule == Case.LeasedRetryWaitsForPhysicalReturn) { Assert.NotNull(f.SecondAuthorTask); Assert.True(f.SecondAuthorTask.IsCompleted); }
        var recovery = f.Host.GetRequiredService<IDurableResourceLeaseRecovery>(); var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        var confirmation = StopConfirmationId.Create("joined-" + f.Partition.Value);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
        var evidence = (await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).Value;
        Assert.Equal(confirmation, evidence.ConfirmationId); Assert.Equal(f.Original, evidence.ReleasedTickets.OrderBy(row => row.PoolName));
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, f.Ct));
        var rivalTickets = await f.TicketsAsync(f.Rival); Assert.Equal(f.Original.Select(row => row.ProviderGeneration + 1), rivalTickets.Select(row => row.ProviderGeneration));
        var rivalActor = f.Actor();
        for (var turn = 0; turn < 16 && (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Status != WorkflowInstanceStatus.Completed; turn++)
            await rivalActor.Runtime.DriveAsync(f.Rival, f.Ct);
        Assert.Equal(1, f.RivalCalls);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value.Status);
        await f.ObserveAsync("joined-exact-confirmation-and-rival-progress");
    }
}
