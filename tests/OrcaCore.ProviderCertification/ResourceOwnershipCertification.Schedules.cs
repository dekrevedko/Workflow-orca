using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting.Tests;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceOwnershipCertification
{
    private static async Task<bool> RunSpecialAsync(Fixture f, Capture gate, Case schedule)
    {
        var ct = f.Ct;
        if (schedule is Case.DirectAdoptionAfterDrift or Case.PromotionAdoptionAfterDrift or Case.ActualAdmissionCheckpoint)
        {
            if (schedule == Case.PromotionAdoptionAfterDrift)
            {
                var blocker = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "blocker", [new("Y", 2)], DateTimeOffset.UtcNow, null);
                Assert.Equal(ResourcePoolAcquireStatus.Granted, (await f.Pools.AcquireAsync(blocker, ct)).Status);
                Assert.Equal(ResourcePoolAcquireStatus.Queued, (await f.Pools.AcquireAsync(f.Request, ct)).Status);
                await f.Pools.ReleaseAsync(new(blocker.HolderInstanceId, blocker.HolderKey, DateTimeOffset.UtcNow), ct);
            }
            else if (schedule == Case.ActualAdmissionCheckpoint)
            {
                var probe = new Probe(f.Governance); var attempts = 0;
                var old = await f.Governance.LoadLatestAsync(f.Partition, ct);
                probe.Before = async (_, observed) =>
                { if (++attempts == 1) { Assert.Equal(f.Checkpoint.StreamVersion.Value, observed[f.Instance]); await f.AdvanceOwnerAsync(); } };
                probe.After = async result =>
                {
                    if (attempts != 1) return;
                    Assert.Equal(old.Version, Assert.IsType<ResourceGovernanceAppendResult.Conflict>(result).ActualVersion);
                    AssertHead(old, await f.Governance.LoadLatestAsync(f.Partition, ct), "R03.StaleAdmissionRejected");
                };
                await using var actor = f.Actor(probe);
                var actualGate = new Capture(null, f);
                var command = new AcquireResourcePoolCommand { CommandId = CommandId.New(), InstanceId = f.Instance,
                    RequestedAt = f.Request.RequestedAt, HolderKey = f.Request.HolderKey, Requirements = f.Request.Requirements,
                    ExpiresAt = null, WaitId = WaitId.Parse(f.Lease.ObligationId), WaitSequence = f.Lease.RegistrationSequence,
                    FiberId = f.Request.FiberId, ScopeId = f.Request.ScopeId, Envelope = f.Envelope,
                    ExpectedStreamVersion = f.Checkpoint.StreamVersion, LeaseObligationId = f.Owner.ObligationId,
                    LeaseProtectionToken = f.Owner.ProtectionToken, LeaseGeneration = f.Owner.Generation,
                    LeaseFiberOccurrence = f.Owner.FiberOccurrence, LeaseScopeOccurrence = f.Owner.ScopeOccurrence };
                var result = await new DurableCommandProcessor(f.Events, actor.GetRequiredService<IResourcePoolStore>())
                    { LeaseCertificationGate = actualGate }.ProcessAsync(command, ct);
                Assert.Equal(DurableCommandOutcome.Conflict, result.Outcome);
                var fact = Assert.Single(actualGate.Facts);
                Assert.True(fact.WorkflowVersion == (await f.Events.LoadCheckpointAsync(f.Instance, ct)).Value.StreamVersion.Value &&
                    fact.WorkflowVersion != f.Checkpoint.StreamVersion.Value,
                    "R03.CallerVsGuardedCheckpoint: B2 must use the actual guarded owner even when the caller W CAS loses");
                Assert.Equal(2, attempts);
            }
            var grantHead = await f.Governance.LoadLatestAsync(f.Partition, ct);
            await using var reader = f.Actor();
            var pools = reader.GetRequiredService<IResourcePoolStore>();
            var adopted = await pools.AcquireAsync(f.Request, ct);
            f.Original = adopted.Tickets.OrderBy(t => t.PoolName, StringComparer.Ordinal).ToArray();
            var proof = await ((IDurableResourceLeaseOwnershipStore)pools).ReadReservationAsync(f.Owner, f.Original, (await f.Events.LoadCheckpointAsync(f.Instance, ct)).Value.StreamVersion.Value, ct);
            Assert.NotNull(proof);
            Assert.True(proof.WorkflowVersion == (await f.Events.LoadCheckpointAsync(f.Instance, ct)).Value.StreamVersion.Value,
                "R03.ActualOwnerCheckpoint: origin must use the checkpoint guarded by the winning reservation");
            Assert.Equal(grantHead.Version, proof.Position.Version);
            await f.Management.ResizeAsync(ResourcePoolName.Create("X"), 3, ResourcePoolOperationId.Create("unrelated-drift"), ct);
            await f.Pools.ExpireTicketsAsync(DateTimeOffset.UtcNow.AddHours(3), ct);
            await f.AdvanceOwnerAsync();
            await using var cold = f.Actor();
            var coldPools = cold.GetRequiredService<IResourcePoolStore>();
            var current = await coldPools.AcquireAsync(f.Request, ct);
            var stable = await ((IDurableResourceLeaseOwnershipStore)coldPools).ReadReservationAsync(f.Owner, current.Tickets, (await f.Events.LoadCheckpointAsync(f.Instance, ct)).Value.StreamVersion.Value, ct);
            Assert.NotNull(stable);
            Assert.Equal(proof.WorkflowVersion, stable.WorkflowVersion);
            Assert.True(proof.Position == stable.Position, "R03.OriginalReservationPosition: cold adoption must retain its original G commit");
            Assert.Equal(proof.Tickets, stable.Tickets);
            Assert.All(stable.Tickets, t => Assert.False(t.ReviewMarked));
            Assert.All(current.Tickets, t => Assert.True(t.ReviewMarked));
        }
        if (schedule is Case.WrongRequestUnits or Case.WrongRequestFiber or Case.WrongReplaySubset)
        {
            var before = await f.Governance.LoadLatestAsync(f.Partition, ct);
            if (schedule == Case.WrongRequestFiber)
            {
                // A real token alone cannot authorize an incomplete new request.
                Assert.NotNull(f.Request.FiberId);
                Assert.Equal(ResourcePoolAcquireStatus.Rejected,
                    (await f.Pools.AcquireAsync(f.Request with { FiberId = null }, ct)).Status);
                AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, ct), "R03.MissingFiberReadOnly");
                var wrongScope = f.Request.ScopeId is null ? new ScopeId("unexpected") : (ScopeId?)null;
                Assert.Equal(ResourcePoolAcquireStatus.Rejected,
                    (await f.Pools.AcquireAsync(f.Request with { ScopeId = wrongScope }, ct)).Status);
                AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, ct), "R03.InvalidScopeReadOnly");
            }
            var wrong = schedule switch
            {
                Case.WrongRequestUnits => f.Request with { Requirements = [new("X", 1), new("Y", 1)] },
                Case.WrongRequestFiber => f.Request with { FiberId = new FiberId("wrong-fiber") },
                _ => f.Request with { Requirements = [new("X", 1)] }
            };
            Assert.True((await f.Pools.AcquireAsync(wrong, ct)).Status == ResourcePoolAcquireStatus.Rejected,
                "R03.ScopedRequestBinding: a real token cannot authorize different requirements or routing");
            AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, ct), "R03.InvalidRequestReadOnly");
            await f.Pools.GetPoolAsync("X", ct);
        }
        if (schedule is Case.LegacyJournalledActivation or Case.LegacyHeld or Case.LegacyHeldObserved or Case.LegacyAttemptInFlight or Case.LegacyJournalWithReview)
        {
            if (schedule == Case.LegacyAttemptInFlight)
            {
                var admission = new DagEventStoreProbe { Inner = f.Events, AfterAppend = batch =>
                { if (batch.Checkpoint?.LastStepPath?.EndsWith(":attempt-admission", StringComparison.Ordinal) == true) throw new Cut(); } };
                await Assert.ThrowsAsync<Cut>(() => f.Runtime(f.Host, events: admission).DriveAsync(f.Instance, ct));
                var checkpoint = (await f.Events.LoadCheckpointAsync(f.Instance, ct)).Value;
                var fiber = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).Fibers);
                Assert.True(fiber.AttemptInFlight); Assert.NotNull(fiber.LogicalOperationKey);
                f.Body.ExpectedOperation = fiber.LogicalOperationKey; f.Body.ExpectedAttempt = fiber.RetryAttempt;
                f.Body.ExpectedDeadline = Assert.IsType<DateTimeOffset>(fiber.TimeoutDeadline);
                // Older provider rows lack the durable positive pre-body marker.
                // Removing only the host acknowledgement no longer simulates that cut.
                var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(f.Events);
                await authority.UpdateAuthorityAsync(f.Instance.Value, (row, _) =>
                {
                    var position = Assert.Single(row.Attempts!);
                    Assert.Equal(fiber.LogicalOperationKey, position.Key);
                    Assert.False(position.Value.DispatchAdmitted);
                    row.Attempts![position.Key] = position.Value with { DispatchAdmitted = null };
                    return true;
                }, ct);
            }
            await EditAsync(f.Governance, f.Partition, state => { state.Remove("ReservationProvenance"); state.Remove("OwnershipConfirmations"); }, ct);
            if (schedule == Case.LegacyAttemptInFlight)
            {
                // The missing marker is not proof of non-entry. Recovery must
                // preserve the exact reservation and reject a physical replay.
                await using var cold = f.Actor();
                for (var attempt = 0; attempt < 3; attempt++) await f.Runtime(cold).DriveAsync(f.Instance, ct);
                Assert.Equal(0, f.Body.Calls);
                Assert.Equal(f.Original, await f.TicketsAsync());
                var blocked = (await f.Events.LoadCheckpointAsync(f.Instance, ct)).Value;
                Assert.Equal("AmbiguousHeld", Assert.Single(DurableExecutionEnvelopeV2.Deserialize(blocked.Payload)
                    .OwnedObligations).LeasePhase);
                // Supply the pre-fault authority value from the known admission
                // cut. This neither clears the recorded ambiguity nor releases.
                var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(f.Events);
                await authority.UpdateAuthorityAsync(f.Instance.Value, (row, _) =>
                {
                    var position = Assert.Single(row.Attempts!);
                    Assert.Null(position.Value.DispatchAdmitted);
                    Assert.Empty(row.Activity);
                    row.Attempts![position.Key] = position.Value with { DispatchAdmitted = false };
                    return true;
                }, ct);
            }
            if (schedule == Case.LegacyJournalWithReview)
            {
                await f.Pools.ExpireTicketsAsync(DateTimeOffset.UtcNow.AddMinutes(90), ct);
                var marked = await f.TicketsAsync(); Assert.True(marked.Single(t => t.PoolName == "X").ReviewMarked);
                Assert.False(marked.Single(t => t.PoolName == "Y").ReviewMarked);
                Assert.Equal(f.Original.Select(t => t.TicketId), marked.Select(t => t.TicketId));
                Assert.Equal(f.Original.Select(t => t.ReviewDeadline), marked.Select(t => t.ReviewDeadline));
            }
            if (schedule == Case.LegacyHeldObserved)
            {
                var observed = new Capture(DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed, f);
                await Assert.ThrowsAsync<Cut>(() => f.Runtime(f.Host, observed).DriveAsync(f.Instance, ct));
                Assert.Equal(DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed, Assert.Single(observed.Facts).Barrier);
                Assert.Equal(0, f.Body.Calls);
            }
            if (schedule is Case.LegacyJournalledActivation or Case.LegacyJournalWithReview)
            {
                var actualHead = await f.Governance.LoadLatestAsync(f.Partition, ct);
                var recovery = new Capture(DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed, f);
                await Assert.ThrowsAsync<Cut>(() => f.Runtime(f.Host, recovery).DriveAsync(f.Instance, ct));
                Assert.Equal(new[] { DurableResourceLeaseCommitBarrier.WorkflowActivationCommitted,
                    DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed }, recovery.Facts.Select(x => x.Barrier));
                var activation = recovery.Observations[0];
                Assert.Equal(actualHead.Version, activation.Fact.GovernanceVersion);
                Assert.Equal(activation.Checkpoint.StreamVersion.Value, activation.Fact.WorkflowVersion);
                if (schedule == Case.LegacyJournalWithReview)
                    Assert.Equal("ReviewMarked", Assert.Single(DurableExecutionEnvelopeV2.Deserialize(activation.Checkpoint.Payload).OwnedObligations).LeasePhase);
                using var raw = JsonDocument.Parse(activation.Head.Record!.Payload);
                var state = raw.RootElement.GetProperty("State");
                Assert.True(!state.TryGetProperty("OwnershipConfirmations", out var confirmations) || confirmations.GetArrayLength() == 0);
                Assert.Equal(0, f.Body.Calls);
            }
        }
        if (schedule is Case.NullReservationProof or Case.NullConfirmationProof or Case.FutureOrigin or Case.FutureConfirmation)
        {
            await EditAsync(f.Governance, f.Partition, state =>
            {
                if (schedule is Case.NullReservationProof or Case.NullConfirmationProof)
                    state[schedule == Case.NullReservationProof ? "ReservationProvenance" : "OwnershipConfirmations"] = null;
                else state[schedule == Case.FutureOrigin ? "ReservationProvenance" : "OwnershipConfirmations"]![0]!["WorkflowVersion"] = f.Checkpoint.StreamVersion.Value + 100;
            }, ct);
            var before = await f.Governance.LoadLatestAsync(f.Partition, ct);
            await using var reader = f.Actor();
            if (schedule is Case.NullReservationProof or Case.NullConfirmationProof)
                await Assert.ThrowsAsync<InvalidOperationException>(() => reader.GetRequiredService<IResourcePoolStore>().GetPoolAsync("X", ct));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await ((IDurableResourceLeaseOwnershipStore)reader.GetRequiredService<IResourcePoolStore>())
                    .ConfirmOwnershipAsync(f.Owner, f.Checkpoint.StreamVersion.Value, f.Original, ct));
            AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, ct), "R03.MalformedProofReadOnly");
            Assert.Equal(0, f.Body.Calls); return true;
        }
        if (schedule is Case.PartialLexicalCache or Case.PartialCacheMissingSecond)
            await f.RewriteOwnerAsync(f.Envelope with { OwnedObligations = [f.Lease with { LeaseTickets = f.Lease.LeaseTickets.Take(1).ToArray() }] });
        if (schedule is Case.MissingSecondTicket or Case.ReplacedSecondTicket or Case.StableTokenMismatch or Case.PartialCacheMissingSecond)
        {
            await EditAsync(f.Governance, f.Partition, state =>
            {
                var tickets = state["Tickets"]!.AsArray(); var second = tickets.Single(t => t!["PoolName"]!.GetValue<string>() == "Y")!;
                if (schedule is Case.MissingSecondTicket or Case.PartialCacheMissingSecond) tickets.Remove(second);
                else if (schedule == Case.ReplacedSecondTicket) second["TicketId"] = Guid.CreateVersion7().ToString("N");
                else second["ProtectionToken"] = "different-token";
            }, ct);
            if (schedule == Case.ReplacedSecondTicket)
            {
                var before = await f.Governance.LoadLatestAsync(f.Partition, ct);
                // Isolate the replaced ticket. A missing execution grant would independently fence the confirmation append.
                var rejected = await InstanceOwnerTests.UnderGrantAsync(f.Events, f.Instance, () =>
                    f.Ownership.ConfirmOwnershipAsync(f.Owner, f.Checkpoint.StreamVersion.Value, f.Original, ct).AsTask(), ct);
                Assert.True(rejected is null, "R03.SecondTicketConfirmationRejected: matching X cannot authorize a replaced Y");
                AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, ct), "R03.NoReceiptForReplacement");
            }
            var result = await f.Runtime(f.Host).DriveAsync(f.Instance, ct);
            var checkpoint = (await f.Events.LoadCheckpointAsync(f.Instance, ct)).Value;
            Assert.True(result.Outcome is DurableSegmentOutcome.Terminal or DurableSegmentOutcome.Parked,
                "R03.StableIntegrity: a stable mismatch must not retry conflicts forever");
            if (schedule != Case.StableTokenMismatch)
                Assert.True(checkpoint.Status == WorkflowInstanceStatus.Failed,
                    "R03.FullJournalOwnsMissingPool: a partial lexical cache must not hide a lost original pool");
            Assert.Equal(0, f.Body.Calls);
            Assert.Equal(schedule == Case.PartialCacheMissingSecond ? 1 : 0, await f.ConfirmationCountAsync());
            Assert.Equal(f.Original.Single(t => t.PoolName == "X"), Assert.Single((await f.Pools.GetPoolAsync("X", ct)).Value.HeldTickets));
            if (schedule == Case.PartialCacheMissingSecond)
            {
                Assert.Contains("MissingPools=[Y]", checkpoint.ErrorSummary, StringComparison.Ordinal);
                Assert.Equal("LeaseLost", Assert.Single(DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload).OwnedObligations).LeasePhase);
            }
            return true;
        }
        if (schedule == Case.PromotedPartialDamage)
        {
            var blocker = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "queue-blocker", [new("Y", 2)], DateTimeOffset.UtcNow, null);
            Assert.Equal(ResourcePoolAcquireStatus.Granted, (await f.Pools.AcquireAsync(blocker, ct)).Status);
            Assert.Equal(DurableSegmentOutcome.Suspended, (await f.Runtime(f.Host).DriveAsync(f.Instance, ct)).Outcome);
            await f.Pools.ReleaseAsync(new(blocker.HolderInstanceId, blocker.HolderKey, DateTimeOffset.UtcNow), ct);
            var original = await f.TicketsAsync();
            await EditAsync(f.Governance, f.Partition, state =>
            {
                var tickets = state["Tickets"]!.AsArray();
                tickets.Remove(tickets.Single(t => t!["PoolName"]!.GetValue<string>() == "Y"));
            }, ct);
            var before = await f.Governance.LoadLatestAsync(f.Partition, ct);
            Assert.Equal(DurableSegmentOutcome.Parked, (await f.Runtime(f.Host).DriveAsync(f.Instance, ct)).Outcome);
            AssertHead(before, await f.Governance.LoadLatestAsync(f.Partition, ct), "R03.DamagedPromotionReadOnly");
            Assert.Equal(original.Single(t => t.PoolName == "X"), Assert.Single((await f.Pools.GetPoolAsync("X", ct)).Value.HeldTickets));
            Assert.Equal(0, f.Body.Calls); return true;
        }
        if (schedule == Case.ActivationCasLoser) await ActivationCasLoserAsync(f);
        if (schedule == Case.PromotionCutIsolation) await PromotionCutIsolationAsync(f);
        if (schedule is Case.PreJournalMissingSecond or Case.PreJournalReplacedSecond or Case.PreJournalMissingAll or Case.CorruptOriginAtReplay or Case.FutureOriginAtReplay)
            return await PreJournalIntegrityAsync(f, schedule);
        if (schedule is Case.ConcurrentConfirmation or Case.OwnerChangesBeforeConfirmation or
            Case.JournalMovesBeforeConfirmation or Case.GovernanceChangesBeforeConfirmation)
            return await ConfirmationRaceAsync(f, schedule);
        if (schedule == Case.ReviewMarkReplay)
        {
            var before = await f.Ownership.ConfirmOwnershipAsync(f.Owner, f.Checkpoint.StreamVersion.Value, f.Original, ct);
            Assert.NotNull(before); Assert.False(before.Created);
            await f.Pools.ExpireTicketsAsync(DateTimeOffset.UtcNow.AddHours(3), ct);
            await f.Management.ResizeAsync(ResourcePoolName.Create("X"), 3, ResourcePoolOperationId.Create("review-drift"), ct);
            await f.AdvanceOwnerAsync(); var current = await f.Governance.LoadLatestAsync(f.Partition, ct);
            await using var cold = f.Actor();
            var replay = await ((IDurableResourceLeaseOwnershipStore)cold.GetRequiredService<IResourcePoolStore>()).ConfirmOwnershipAsync(f.Owner,
                (await f.Events.LoadCheckpointAsync(f.Instance, ct)).Value.StreamVersion.Value, f.Original, ct);
            Assert.NotNull(replay); Assert.False(replay.Created);
            Assert.True(before.Proof.Position == replay.Proof.Position && before.Proof.WorkflowVersion == replay.Proof.WorkflowVersion,
                "R03.OriginalConfirmationPosition: replay must return the immutable original W/G positions");
            Assert.Equal(before.Proof.Tickets, replay.Proof.Tickets);
            AssertHead(current, await f.Governance.LoadLatestAsync(f.Partition, ct), "R03.ReadOnlyConfirmationReplay");
        }
        if (schedule is Case.PreActivationClosure or Case.StopReceiptGap)
            return await ClosureAsync(f, schedule);
        return false;
    }

    private static async Task<bool> ConfirmationRaceAsync(Fixture f, Case schedule)
    {
        var baseline = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); var probe = new Probe(f.Governance); var attempts = 0;
        DurableResourceLeaseConfirmation? competitor = null;
        var ownerMoves = schedule is Case.OwnerChangesBeforeConfirmation or Case.JournalMovesBeforeConfirmation;
        IReadOnlyDictionary<InstanceId, long>? firstObserved = null;
        probe.Before = async (_, observed) =>
        {
            if (++attempts != 1) return;
            firstObserved = observed;
            if (schedule == Case.ConcurrentConfirmation)
            {
                await using var other = f.Actor();
                competitor = await ((IDurableResourceLeaseOwnershipStore)other.GetRequiredService<IResourcePoolStore>())
                    .ConfirmOwnershipAsync(f.Owner, f.Checkpoint.StreamVersion.Value, f.Original, f.Ct);
                Assert.NotNull(competitor); Assert.True(competitor.Created);
            }
            else if (schedule == Case.OwnerChangesBeforeConfirmation)
            {
                var closing = new DagEventStoreProbe { Inner = f.Events, AfterAppend = batch =>
                { if (batch.Events.OfType<WorkflowCancellationRequestedEvent>().Any()) throw new Cut(); } };
                await Assert.ThrowsAsync<Cut>(() => new DurableCommandProcessor(closing, f.Pools).ProcessAsync(new CancelWorkflowCommand
                { CommandId = CommandId.New(), InstanceId = f.Instance, RequestedAt = DateTimeOffset.UtcNow }, f.Ct));
            }
            else if (schedule == Case.JournalMovesBeforeConfirmation)
            {
                var stream = new WorkflowStreamId(f.Instance);
                var appended = await InstanceOwnerTests.AppendFixtureAsync(f.Events, new ProviderCommitBatch
                {
                    StreamId = stream,
                    ExpectedVersion = f.Checkpoint.StreamVersion,
                    Events = [new WorkflowCancellationRequestedEvent
                    {
                        InstanceId = f.Instance,
                        EventId = EventId.Create("journal-only-cancellation"),
                        CommandId = CommandId.New(),
                        CausationId = CausationId.New(),
                        OccurredAt = DateTimeOffset.UtcNow
                    }]
                }, f.Ct);
                Assert.True(appended.IsSuccess);
                var checkpoint = (await f.Events.LoadCheckpointAsync(f.Instance, f.Ct)).Value;
                Assert.Equal(f.Checkpoint.StreamVersion, checkpoint.StreamVersion);
                Assert.IsType<WorkflowCancellationRequestedEvent>(Assert.Single(await f.Events.LoadTailAsync(
                    stream, checkpoint.StreamVersion, f.Ct)));
            }
            else await f.Management.ResizeAsync(ResourcePoolName.Create("X"), 3, ResourcePoolOperationId.Create("g-rival"), f.Ct);
        };
        probe.After = async result =>
        {
            if (attempts != 1) return;
            var expected = ownerMoves ? baseline.Version : baseline.Version + 1;
            Assert.True(result is ResourceGovernanceAppendResult.Conflict c && c.ActualVersion == expected,
                "R03.ConfirmationFence: stale proposal must lose before retry");
            Assert.Equal(schedule == Case.ConcurrentConfirmation ? 1 : 0, await f.ConfirmationCountAsync());
            if (ownerMoves)
                AssertHead(baseline, await f.Governance.LoadLatestAsync(f.Partition, f.Ct), "R03.OwnerFenceUnchangedG");
            Assert.Equal(0, f.Body.Calls);
            Assert.True(firstObserved!.TryGetValue(f.Instance, out var guardedW) && guardedW == f.Checkpoint.StreamVersion.Value,
                "R03.ConfirmationOwnerMap: native confirmation must carry its exact workflow journal fence");
        };
        await using var actor = f.Actor(probe);
        var result = await InstanceOwnerTests.UnderGrantAsync(f.Events, f.Instance, () =>
            ((IDurableResourceLeaseOwnershipStore)actor.GetRequiredService<IResourcePoolStore>())
                .ConfirmOwnershipAsync(f.Owner, f.Checkpoint.StreamVersion.Value, f.Original, f.Ct).AsTask(), f.Ct);
        if (ownerMoves)
        { Assert.Null(result); Assert.Equal(0, await f.ConfirmationCountAsync()); return true; }
        Assert.NotNull(result);
        if (schedule == Case.ConcurrentConfirmation)
        {
            Assert.False(result.Created); Assert.Equal(competitor!.Proof.Position, result.Proof.Position);
            Assert.Equal(competitor.Proof.WorkflowVersion, result.Proof.WorkflowVersion); Assert.Equal(competitor.Proof.Tickets, result.Proof.Tickets);
            Assert.Equal(baseline.Version + 1, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        }
        else Assert.Equal(baseline.Version + 2, result.Proof.Position.Version);
        Assert.Equal(1, await f.ConfirmationCountAsync()); return false;
    }

    private static async Task<bool> ClosureAsync(Fixture f, Case schedule)
    {
        await new DurableCommandProcessor(f.Events, f.Pools).ProcessAsync(new CancelWorkflowCommand
        { CommandId = CommandId.New(), InstanceId = f.Instance, RequestedAt = DateTimeOffset.UtcNow }, f.Ct);
        if (schedule == Case.PreActivationClosure)
        {
            await f.Runtime(f.Host).DriveAsync(f.Instance, f.Ct);
            Assert.Equal(ResourcePoolAcquireStatus.Rejected, (await f.Pools.AcquireAsync(f.Request, f.Ct)).Status);
            var receipt = (await f.Pools.GetReleaseEvidenceAsync(f.Request.ProtectionToken!, f.Ct)).Value;
            Assert.Equal(f.Original, receipt.ReleasedTickets.OrderBy(t => t.PoolName, StringComparer.Ordinal));
            Assert.Empty((await f.Pools.ListPoolsAsync(f.Ct)).SelectMany(p => p.HeldTickets));
        }
        else
        {
            var detached = (await f.Events.LoadCheckpointAsync(f.Instance, f.Ct)).Value;
            Assert.Equal("Quarantined", Assert.Single(DurableExecutionEnvelopeV2.Deserialize(detached.Payload).OwnedObligations).LeasePhase);
            var id = StopConfirmationId.Create("physical-stop");
            Assert.Equal(ResourcePoolStopConfirmationStatus.Released, await f.Pools.ConfirmAndReleaseAsync(
                new(f.Instance, f.Owner.HolderKey, f.Request.ProtectionToken!, id, DateTimeOffset.UtcNow), f.Ct));
            Assert.Equal(detached.StreamVersion, (await f.Events.LoadCheckpointAsync(f.Instance, f.Ct)).Value.StreamVersion);
            var rival = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "successor", f.Request.Requirements, DateTimeOffset.UtcNow, null);
            var successor = await f.Pools.AcquireAsync(rival, f.Ct); Assert.Equal(ResourcePoolAcquireStatus.Granted, successor.Status);
            var recovery = new DurableResourceLeaseRecovery(new DurableCommandProcessor(f.Events, f.Pools), f.Host.GetRequiredService<IWorkflowProjectionStore>());
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                await recovery.ConfirmProtectedWorkStoppedAsync(f.Request.ProtectionToken!, id, f.Ct));
            Assert.Equal("Released", Assert.Single(DurableExecutionEnvelopeV2.Deserialize((await f.Events.LoadCheckpointAsync(f.Instance, f.Ct)).Value.Payload).OwnedObligations).LeasePhase);
            Assert.Equal(successor.Tickets, (await f.Pools.ListPoolsAsync(f.Ct)).SelectMany(p => p.HeldTickets).OrderBy(t => t.PoolName));
        }
        Assert.Equal(0, f.Body.Calls); Assert.Equal(0, await f.ConfirmationCountAsync()); return true;
    }
}
