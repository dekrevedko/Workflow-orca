using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementProcessCertification
{
    // This actor belongs to the controller, not either submitter process. Its own Task
    // survives the kill and performs an observed real SQL effect before it is joined.
    private sealed class ExternalJob(Ledger ledger, Entry admission)
    {
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Effect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Perform = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal async Task RunAsync(CancellationToken ct)
        {
            var actor = "actor-" + Guid.CreateVersion7().ToString("N");
            Assert.Equal(1, await ledger.ClaimJobAsync(admission, actor, ct));
            Assert.Equal(0, await ledger.ClaimJobAsync(admission, "competing-actor", ct));
            var identity = admission with { Pid = Environment.ProcessId };
            await ledger.AddAsync(identity with { Kind = "external-job-entry" }, ct); Ready.TrySetResult();
            await Perform.Task.WaitAsync(ct);
            Assert.Equal(1, await ledger.EffectJobAsync(admission, actor, ct));
            await ledger.AddAsync(identity with { Kind = "external-effect-after-submitter-death" }, ct); Effect.TrySetResult();
            await Stop.Task.WaitAsync(ct);
            await ledger.AddAsync(identity with { Kind = "external-job-return" }, ct);
            Assert.Equal(1, await ledger.ReturnJobAsync(admission, actor, ct));
        }
    }
    private sealed class RivalBody(Parameters p, Ledger ledger, IWorkflowEventStore events) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken ct)
        {
            var cp = (await events.LoadCheckpointAsync(context.Execution.WorkflowInstanceId, ct)).Value;
            var env = DurableExecutionEnvelopeV2.Deserialize(cp.Payload); var fiber = Assert.Single(env.Fibers, row => row.AttemptInFlight);
            var entry = new Entry("rival-entry", p.Nonce, Environment.ProcessId, context.Execution.WorkflowInstanceId.ToString(),
                context.ResourceLease!.ProtectionToken.Value, context.Execution.OperationId.Value, context.Execution.AttemptNumber,
                fiber.TimeoutDeadline!.Value, Assert.Single(env.OwnedObligations, row => row.ProtectionToken == context.ResourceLease.ProtectionToken.Value).LeasePhase!, cp.StreamVersion.Value);
            await ledger.AddAsync(entry, ct); await ledger.AddAsync(entry with { Kind = "rival-effect" }, ct);
            await ledger.AddAsync(entry with { Kind = "rival-return" }, ct); return new StepResult.Completed();
        }
    }
    private static DurableLeaseTicketState Persisted(ResourcePoolTicket ticket) => new()
    { TicketId = ticket.TicketId.ToString("N"), PoolName = ticket.PoolName, Units = ticket.Count, ProviderGeneration = ticket.ProviderGeneration, ReviewDeadline = ticket.ReviewDeadline, ReviewMarked = ticket.ReviewMarked };
    public static async Task ControllerAsync(Func<IServiceCollection> services, Type providerType, string workerAssembly,
        string workerMethod, string connection, string schema, string table, bool expired, Ledger ledger)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3)); var ct = timeout.Token;
        var nonce = "r05-" + Guid.CreateVersion7().ToString("N");
        var root = Environment.GetEnvironmentVariable("ORCA_R05_OUTPUT") ?? Path.Combine(Path.GetTempPath(), "orca-r05-process");
        var directory = Path.Combine(root, nonce); Directory.CreateDirectory(directory);
        var p = new Parameters(nonce, Guid.CreateVersion7().ToString(), Guid.CreateVersion7().ToString(), directory, expired);
        await using var first = new Worker(workerAssembly, workerMethod, connection, schema, table, p, "seed");
        var marker = await first.WaitForMarkerAsync("entered.json", ct);
        var seed = Assert.Single(await ledger.ReadAsync(ct), row => row.Kind == "physical-entry");
        Assert.Equal(first.Id, seed.Pid); Assert.Equal(marker.Instance, seed.Instance); Assert.Equal(p.Nonce, seed.Nonce);
        Assert.Equal(Hash(typeof(DurableCommandProcessor).Assembly.Location), marker.EngineHash);
        Assert.Equal(Hash(typeof(ResourceSettlementProcessCertification).Assembly.Location), marker.CertificationHash);
        Assert.Equal(1, seed.Ordinal); Assert.Equal(Start + Timeout, seed.Deadline); Assert.Equal("Held", seed.LeasePhase);
        var clock = new Clock(Start + Timeout - (expired ? TimeSpan.Zero : TimeSpan.FromSeconds(1)));
        var collection = services(); collection.AddTransient(sp => new RivalBody(p, ledger, sp.GetRequiredService<IWorkflowEventStore>()));
        await using var reader = Build(collection, p, clock, ledger, "controller");
        var events = reader.GetRequiredService<IWorkflowEventStore>(); var pools = reader.GetRequiredService<IResourcePoolStore>();
        var governance = reader.GetRequiredService<IDurableResourceGovernanceStore>(); var partition = ResourceGovernancePartitionId.Create(nonce);
        OutcomeProviderClock.Set(events, clock.TimeProvider.GetUtcNow());
        var owner = InstanceId.Parse(seed.Instance); var token = LeaseProtectionToken.Parse(seed.Token);
        var initial = (await events.LoadCheckpointAsync(owner, ct)).Value;
        var lease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(initial.Payload).OwnedObligations, row => row.ProtectionToken == seed.Token);
        var original = (await pools.ListPoolsAsync(ct)).SelectMany(row => row.HeldTickets).OrderBy(row => row.PoolName).ToArray();
        Assert.Equal(2, original.Length); Assert.Equal(new[] { 1, 2 }, original.Select(row => row.Count));
        Assert.NotEqual(original[0].ProviderGeneration, original[1].ProviderGeneration);
        Assert.All(original, row =>
        {
            Assert.Equal(owner, row.HolderInstanceId); Assert.Equal(lease.HolderKey, row.HolderKey);
            Assert.Equal(lease.FiberId, row.FiberId!.Value.Value); Assert.Equal(lease.ScopeId, row.ScopeId?.Value);
        });
        Assert.Equal(new[] { ("X",1), ("Y",2) }, lease.LeaseRequirements.Select(row => (row.PoolName, row.Count)));
        Assert.Equal(original.Select(Persisted), lease.LeaseTickets.OrderBy(row => row.PoolName));
        async Task<JsonElement> OriginalProofAsync()
        {
            var g = await governance.LoadLatestAsync(partition, ct); using var raw = JsonDocument.Parse(g.Record!.Payload);
            var state = raw.RootElement.GetProperty("State");
            var aTickets = state.GetProperty("Tickets").EnumerateArray().Where(row => row.GetProperty("InstanceId").GetString() == seed.Instance).OrderBy(row => row.GetProperty("PoolName").GetString()).ToArray();
            Assert.Equal(2, aTickets.Length);
            var proof = Assert.Single(state.GetProperty("OwnershipConfirmations").EnumerateArray(), row => row.GetProperty("ProtectionToken").GetString() == seed.Token);
            Assert.Equal(seed.Instance, proof.GetProperty("InstanceId").GetString());
            Assert.Equal(0, proof.GetProperty("Generation").GetInt32()); Assert.Equal(lease.ObligationId, proof.GetProperty("ObligationId").GetString());
            Assert.Equal(lease.FiberId, proof.GetProperty("FiberOccurrence").GetString()); Assert.Equal(lease.ScopeId ?? "root", proof.GetProperty("ScopeOccurrence").GetString());
            Assert.Equal(lease.HolderKey, proof.GetProperty("HolderKey").GetString());
            Assert.True(proof.GetProperty("WorkflowVersion").GetInt64() < seed.W);
            Assert.InRange(proof.GetProperty("GovernanceVersion").GetInt64(), 1, g.Version);
            Assert.Equal(new[] { ("X",1), ("Y",2) }, proof.GetProperty("Requirements").EnumerateArray().Select(row => (row.GetProperty("PoolName").GetString()!, row.GetProperty("Units").GetInt32())));
            var proofTickets = proof.GetProperty("Tickets").EnumerateArray().OrderBy(row => row.GetProperty("PoolName").GetString()).ToArray();
            Assert.Equal(2, proofTickets.Length);
            for (var i = 0; i < 2; i++) Assert.True(JsonElement.DeepEquals(aTickets[i], proofTickets[i]));
            return proof.Clone();
        }
        var originalProof = await OriginalProofAsync();
        var rivalDefinition = Workflow.Durable<int>(DefinitionId.Parse(p.RivalDefinition), DefinitionVersion.Initial).Init<string>(_ => 0)
            .AcquireResources(Request(), scope => scope.Then<RivalBody>().WithStepTimeout(Timeout)).End().Build();
        var rivalPort = new BoundaryPort(p, events, reader.GetRequiredService<IWorkflowStartIdempotencyStore>(), "rival")
            { Inner = events };
        var commands = new DurableCommandRuntime(rivalPort, pools)
            { AuthorityPort = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events) };
        var rivalRuntime = new DurableWorkflowRuntime(new DurableCommandProcessor(commands), new DurableDefinitionRegistry(reader), clock.TimeProvider);
        rivalRuntime.RegisterDefinition(rivalDefinition);
        var rival = (await rivalRuntime.StartOrGetAsync<string, int>(nonce + "-B", rivalDefinition.DefinitionId, rivalDefinition.DefinitionVersion, "rival", ct)).InstanceId;
        async Task HeldAsync()
        {
            foreach (var name in new[] { "X", "Y" })
            { var pool = (await pools.GetPoolAsync(name, ct)).Value; Assert.Equal(0, pool.AvailableCapacity); Assert.Contains(pool.QueuedWaiters, row => row.HolderInstanceId.Equals(rival)); }
            Assert.Equal(original, (await pools.ListPoolsAsync(ct)).SelectMany(row => row.HeldTickets).Where(row => row.HolderInstanceId.Equals(owner)).OrderBy(row => row.PoolName));
            Assert.DoesNotContain(await ledger.ReadAsync(ct), row => row.Kind == "rival-entry");
        }
        async Task SnapshotAsync(string phase)
        {
            var cp = (await events.LoadCheckpointAsync(owner, ct)).Value; var g = await governance.LoadLatestAsync(partition, ct);
            using var raw = JsonDocument.Parse(g.Record!.Payload);
            var state = raw.RootElement.GetProperty("State");
            foreach (var ticket in state.GetProperty("Tickets").EnumerateArray().Where(row => row.GetProperty("InstanceId").GetString() == seed.Instance))
            {
                var value = original.Single(row => row.PoolName == ticket.GetProperty("PoolName").GetString());
                Assert.Equal(seed.Token, ticket.GetProperty("ProtectionToken").GetString());
                Assert.Equal(lease.HolderKey, ticket.GetProperty("HolderKey").GetString());
                Assert.Equal(lease.FiberId, ticket.GetProperty("FiberOccurrence").GetString()); Assert.Equal(lease.ScopeId, ticket.GetProperty("ScopeOccurrence").GetString());
                Assert.Equal(value.TicketId.ToString("N"), ticket.GetProperty("TicketId").GetString());
                Assert.Equal(value.Count, ticket.GetProperty("Units").GetInt32()); Assert.Equal(value.ProviderGeneration, ticket.GetProperty("ProviderGeneration").GetInt64());
                Assert.Equal(value.ReviewDeadline, ticket.GetProperty("ReviewDeadline").GetDateTimeOffset()); Assert.Equal(value.ReviewMarked, ticket.GetProperty("ReviewMarked").GetBoolean());
            }
            await File.WriteAllBytesAsync(Path.Combine(directory, phase + ".json"), JsonSerializer.SerializeToUtf8Bytes(new
            { phase, firstPid = first.Id, first.HasExited, first.KillIssued, W = (await new DurableAggregateLoader(events).LoadAsync(owner, ct)).StreamVersion.Value,
                job = await ledger.ReadJobAsync(seed, ct), checkpoint = cp, workflow = Encoding.UTF8.GetString(cp.Payload), G = g.Version, governance = Encoding.UTF8.GetString(g.Record!.Payload.Span), physical = await ledger.ReadAsync(ct) }), ct);
        }
        var job = new ExternalJob(ledger, seed); var jobTask = job.RunAsync(ct);
        try
        {
            await job.Ready.Task.WaitAsync(ct); Assert.False(jobTask.IsCompleted); await HeldAsync(); await SnapshotAsync("01-before-kill-job-running");
            Assert.False(first.HasExited); await first.KillAsync(); Assert.True(first.KillIssued); Assert.True(first.HasExited); Assert.NotEqual(0, first.ExitCode);
            Assert.False(jobTask.IsCompleted); job.Perform.TrySetResult(); await job.Effect.Task.WaitAsync(ct);
            Assert.Single(await ledger.ReadAsync(ct), row => row.Kind == "external-effect-after-submitter-death");
            Assert.DoesNotContain(await ledger.ReadAsync(ct), row => row.Kind is "physical-return" or "external-job-return");
            await HeldAsync(); await SnapshotAsync("02-after-death-before-recovery");
            // Only the supervisor that killed and joined this particular seed
            // can attest its invocation stopped. Nothing here establishes
            // whether the external job stopped or permits releasing the lease.
            Assert.Equal(first.Id, seed.Pid);
            var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events);
            var dispatch = await authority.UpdateAuthorityAsync(owner.Value, (row, now) =>
            {
                var activity = Assert.Single(row.Activity.Values);
                Assert.Null(activity.Returned);
                Assert.True(activity.Dispatch.Protected);
                Assert.Equal((owner.Value, seed.Operation, seed.Ordinal, seed.Deadline),
                    (activity.Dispatch.Grant.Instance, activity.Dispatch.Operation, activity.Dispatch.Attempt, activity.Dispatch.Deadline!.Value));
                Assert.False(row.Owns(activity.Dispatch.Grant, now));
                return activity.Dispatch;
            }, ct);
            Assert.True(await authority.UpdateAuthorityAsync(owner.Value,
                (row, now) => row.RecordReturn(dispatch, now), ct));
            await HeldAsync();
            await using var recovered = new Worker(workerAssembly, workerMethod, connection, schema, table, p, "recover");
            var boundaryMarker = await recovered.WaitForMarkerAsync("boundary.json", ct);
            Assert.Equal(marker.Instance, boundaryMarker.Instance);
            Assert.False(recovered.HasExited); Assert.False(jobTask.IsCompleted);
            var atBoundary = (await events.LoadCheckpointAsync(owner, ct)).Value;
            var boundaryEnvelope = DurableExecutionEnvelopeV2.Deserialize(atBoundary.Payload);
            if (!expired)
            {
                var admitted = Assert.Single(boundaryEnvelope.Fibers, row => row.AttemptInFlight);
                Assert.Equal((seed.Operation, seed.Ordinal, seed.Deadline), (admitted.LogicalOperationKey, admitted.RetryAttempt, admitted.TimeoutDeadline!.Value));
                Assert.Single(await ledger.ReadAsync(ct), row => row.Kind == "job-observed-Running");
            }
            await SnapshotAsync("03-live-recovery-entry-or-native-expired-failure");
            Assert.True(JsonElement.DeepEquals(originalProof, await OriginalProofAsync()));
            if (expired)
            {
                var atFailure = await ledger.ReadAsync(ct);
                Assert.True(atBoundary.Status == WorkflowInstanceStatus.Failed &&
                    !atFailure.Any(row => row.Kind == "physical-entry" && row.Pid == recovered.Id),
                    "R05.RecoveredOriginalDeadlineWins: recovery at the original deadline must fail before any replacement author invocation");
                var failedFiber = Assert.Single(boundaryEnvelope.Fibers, row => row.Failure is not null);
                Assert.Equal("WF-STEP-TIMEOUT", failedFiber.Failure!.Code);
                Assert.Equal((seed.Operation, seed.Ordinal, seed.Deadline), (failedFiber.LogicalOperationKey, failedFiber.RetryAttempt, failedFiber.TimeoutDeadline!.Value));
            }
            Assert.Equal("Running", (await ledger.ReadJobAsync(seed, ct)).Phase);
            await File.WriteAllTextAsync(Path.Combine(directory, "resume"), "", ct);
            var recoveredMarker = await recovered.ExpectPassAsync("recovered.json", ct);
            Assert.NotEqual(first.Id, recovered.Id); Assert.Equal(marker.Instance, recoveredMarker.Instance);
            Assert.Equal(marker.EngineHash, recoveredMarker.EngineHash); Assert.Equal(marker.CertificationHash, recoveredMarker.CertificationHash);
            await SnapshotAsync("04-recovered-worker-joined-before-external-stop");
            var physical = await ledger.ReadAsync(ct); var entries = physical.Where(row => row.Kind == "physical-entry").ToArray();
            Assert.Equal(expired ? 1 : 2, entries.Length); Assert.Equal(expired ? 0 : 1, physical.Count(row => row.Kind == "physical-return"));
            Assert.Equal(expired ? 1 : 2, physical.Count(row => row.Kind == "submit"));
            Assert.Single(physical, row => row.Kind == "external-job-entry"); Assert.False(jobTask.IsCompleted);
            if (!expired)
            {
                var replay = Assert.Single(entries, row => row.Pid == recovered.Id);
                Assert.Equal((seed.Instance, seed.Token, seed.Operation, seed.Ordinal, seed.Deadline), (replay.Instance, replay.Token, replay.Operation, replay.Ordinal, replay.Deadline));
                Assert.True(replay.LeasePhase == "AmbiguousHeld", "R05.RecoveredEntryAmbiguous: an actual post-entry process loss must commit ambiguity before redispatch");
            }
            var boundaryLease = boundaryEnvelope.OwnedObligations.SingleOrDefault(row => row.ProtectionToken == seed.Token);
            var committed = (await File.ReadAllLinesAsync(Path.Combine(directory, "recover-commits.jsonl"), ct)).Select(row => JsonSerializer.Deserialize<NativeCommit>(row)!).ToArray();
            var quarantineEntry = Assert.Single(committed.SelectMany(row => row.QuarantineEntries ?? []), row => row.Token == seed.Token);
            Assert.True(boundaryLease?.LeasePhase == (expired ? "Quarantined" : "AmbiguousHeld"),
                "R05.RecoveredScopeQuarantine: independent native entry/failure W must retain the complete original obligation before acknowledgement");
            var quarantined = lease with
            {
                LeasePhase = "Quarantined", LeaseQuarantinedAt = quarantineEntry.At,
                DependentFiberId = lease.FiberId, DependentScopeId = lease.ScopeId
            };
            var expectedBoundary = expired
                ? quarantined with { ProtectedEffects = new([], []) }
                : lease with { LeasePhase = "AmbiguousHeld" };
            Assert.Equal(JsonSerializer.Serialize(expectedBoundary), JsonSerializer.Serialize(boundaryLease));
            if (!expired) Assert.Equal(Assert.Single(entries, row => row.Pid == recovered.Id).W, atBoundary.StreamVersion.Value);
            var final = (await events.LoadCheckpointAsync(owner, ct)).Value;
            Assert.Equal(expired ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.Completed, final.Status);
            var env = DurableExecutionEnvelopeV2.Deserialize(final.Payload);
            var detached = env.OwnedObligations.SingleOrDefault(row => row.ProtectionToken == seed.Token);
            Assert.True(detached?.LeasePhase == "Quarantined", "R05.RecoveredScopeQuarantine: a lost submitter retains full capacity after recovery outcome");
            var effects = Assert.IsType<DurableProtectedEffectHistory>(detached.ProtectedEffects);
            Assert.Empty(effects.PendingExternalWork);
            if (expired) Assert.Empty(effects.Observations);
            else
            {
                var observation = Assert.Single(effects.Observations);
                var replay = await authority.UpdateAuthorityAsync(owner.Value, (row, _) =>
                {
                    var activity = Assert.Single(row.Activity.Values, item => item.Dispatch.Id != dispatch.Id);
                    Assert.NotNull(activity.Returned);
                    return activity.Dispatch;
                }, ct);
                var grant = replay.Grant;
                Assert.Equal((seed.Operation, seed.Ordinal, seed.Deadline),
                    (replay.Operation, replay.Attempt, replay.Deadline!.Value));
                Assert.Matches("^[0-9a-f]{64}$", observation.Dispatch.OccurrenceDigest);
                var expectedDispatch = new DurableProtectedDispatch(grant.Store, grant.Boot, grant.Epoch,
                    grant.Revision, grant.ControlRevision, replay.Id, replay.EvidenceCorrelation!.Value,
                    replay.Operation, replay.Attempt, replay.Deadline, observation.Dispatch.OccurrenceDigest);
                Assert.Equal(new DurableProtectedObservation(expectedDispatch, "engine", 1,
                    env.PlanBinding.ContractDigest!, "Completed", null, null, null), observation);
            }
            Assert.Equal(JsonSerializer.Serialize(quarantined with { ProtectedEffects = effects }), JsonSerializer.Serialize(detached));
            var history = await events.LoadTailAsync(new(owner), StreamVersion.Empty, ct);
            Assert.NotEqual("Quarantined", quarantineEntry.PriorPhase);
            var transitionEvents = history.Skip(checked((int)quarantineEntry.PriorW)).Take(quarantineEntry.EventIds.Length).ToArray();
            Assert.NotEmpty(transitionEvents); Assert.Equal(quarantineEntry.EventIds, transitionEvents.Select(row => row.EventId));
            Assert.All(transitionEvents, row => Assert.Equal(quarantineEntry.At, row.OccurredAt));
            Assert.DoesNotContain(history, row => row is WorkflowResourcePoolReleasedEvent);
            if (expired)
            {
                var failedEvent = Assert.Single(history.OfType<WorkflowStepFailedEvent>());
                Assert.StartsWith("WF-STEP-TIMEOUT:", failedEvent.ErrorSummary, StringComparison.Ordinal);
                Assert.Equal(WorkflowInstanceStatus.Failed, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
                var commits = (await File.ReadAllLinesAsync(Path.Combine(directory, "recover-commits.jsonl"), ct)).Select(row => JsonSerializer.Deserialize<NativeCommit>(row)!).ToArray();
                Assert.DoesNotContain(commits, row => row.Path?.EndsWith(":attempt-admission", StringComparison.Ordinal) == true || row.Path?.Contains(":retry:", StringComparison.Ordinal) == true);
                Assert.DoesNotContain(history.OfType<WorkflowStepCompletedEvent>(), row => row.StepPath.Contains("/lease/", StringComparison.Ordinal));
            }
            await HeldAsync(); Assert.False((await pools.GetReleaseEvidenceAsync(token, ct)).HasValue);
            job.Stop.TrySetResult(); await jobTask; Assert.True(jobTask.IsCompletedSuccessfully); Assert.Equal("Returned", (await ledger.ReadJobAsync(seed, ct)).Phase);
            Assert.Single(await ledger.ReadAsync(ct), row => row.Kind == "external-job-return");
            var recovery = reader.GetRequiredService<IDurableResourceLeaseRecovery>(); var confirmation = StopConfirmationId.Create(nonce + "-joined");
            Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, ct));
            var receipt = (await pools.GetReleaseEvidenceAsync(token, ct)).Value; Assert.Equal(confirmation, receipt.ConfirmationId);
            Assert.Equal(original, receipt.ReleasedTickets.OrderBy(row => row.PoolName));
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, await recovery.ConfirmProtectedWorkStoppedAsync(token, confirmation, ct));
            var tombstone = Assert.Single(DurableExecutionEnvelopeV2.Deserialize((await events.LoadCheckpointAsync(owner, ct)).Value.Payload).OwnedObligations, row => row.ProtectionToken == seed.Token);
            Assert.Equal(JsonSerializer.Serialize(detached with { LeasePhase = "Released", AcceptedConfirmationId = confirmation.Value }), JsonSerializer.Serialize(tombstone));
            var promoted = (await pools.ListPoolsAsync(ct)).SelectMany(row => row.HeldTickets).Where(row => row.HolderInstanceId.Equals(rival)).OrderBy(row => row.PoolName).ToArray();
            Assert.Equal(original.Select(row => row.ProviderGeneration + 1), promoted.Select(row => row.ProviderGeneration));
            Assert.Equal(new[] { ("X",1), ("Y",2) }, promoted.Select(row => (row.PoolName, row.Count)));
            var rivalLease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize((await events.LoadCheckpointAsync(rival, ct)).Value.Payload).OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
            Assert.All(promoted, row => { Assert.Equal(rivalLease.HolderKey, row.HolderKey); Assert.Equal(rivalLease.FiberId, row.FiberId!.Value.Value); Assert.Equal(rivalLease.ScopeId, row.ScopeId?.Value); });
            Assert.All(promoted, row => Assert.DoesNotContain(original, old => old.TicketId == row.TicketId));
            var finished = await ProtectedLeaseVisits.DriveAsync(rivalRuntime, rival,
                reader.GetRequiredService<IWorkflowOutboxStore>(), () => rivalPort.LastCommit, ct);
            Assert.Equal(DurableSegmentOutcome.Terminal, finished.Outcome);
            var bEntry = Assert.Single(await ledger.ReadAsync(ct), row => row.Kind == "rival-entry");
            Assert.NotEqual(seed.Token, bEntry.Token); Assert.NotEqual(seed.Operation, bEntry.Operation); Assert.Equal(rival.ToString(), bEntry.Instance);
            Assert.Single(await ledger.ReadAsync(ct), row => row.Kind == "rival-effect"); Assert.Single(await ledger.ReadAsync(ct), row => row.Kind == "rival-return");
            Assert.Equal(WorkflowInstanceStatus.Completed, (await events.LoadCheckpointAsync(rival, ct)).Value.Status);
            await SnapshotAsync("05-confirmed-after-actual-job-join-and-rival-progress");
            await File.WriteAllBytesAsync(Path.Combine(directory, "verified.json"), JsonSerializer.SerializeToUtf8Bytes(new
            { nonce, expired, seedPid = first.Id, recoveredPid = recovered.Id, killed = first.KillIssued, seedExitCode = first.ExitCode,
                recoveryExitCode = recovered.ExitCode, externalActorPid = Environment.ProcessId, externalTaskJoined = jobTask.IsCompletedSuccessfully,
                original, promoted, marker.EngineHash, marker.CertificationHash, physical = await ledger.ReadAsync(ct) }), ct);
        }
        finally
        {
            job.Perform.TrySetResult(); job.Stop.TrySetResult();
            try { await jobTask; } catch (Exception) { /* Retain the original native failure. */ }
            TestContext.Current.TestOutputHelper!.WriteLine("R05 process evidence=" + directory);
        }
    }
}
