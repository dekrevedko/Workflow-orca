using System.Data.Common;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class PromotionRecoveryCertification
{
    public static async Task HintRaceAsync(Func<IServiceCollection> provider, Type providerType,
        Func<DbConnection> connect, string schema, bool sqlServer)
    {
        await using var f = new Fixture(provider, providerType, connect, schema, sqlServer);
        var setup = await f.RootAsync("setup");
        var producer = await f.RootAsync("first-producer");
        var a = await f.StartAsync(setup, "a", 1);
        await f.DriveToWaitAsync(setup, a, "a-0");
        var aTicket = Ticket(await f.PoolAsync(setup), a);
        var b = await f.StartAsync(setup, "b", 2);
        await f.DriveToQueuedAsync(setup, b);
        var beforeFirst = await f.ReadAsync(setup, b);
        var first = RequirePending(beforeFirst);
        await f.ResizeAsync(producer, 2);
        var firstPromotion = await f.ReadAsync(setup, b);
        var firstTicket = Ticket(firstPromotion.Pool, b);
        AssertPromotion(beforeFirst, firstPromotion, first, firstTicket);
        var oldHint = producer.RequireHint();
        Assert.Equal(first.Owner, oldHint);
        await producer.DisposeAsync();

        var driver = await f.RootAsync("first-activation");
        f.Work.HoldB1 = true;
        var drive = f.DriveToWaitAsync(driver, b, "b-0");
        InstanceId c;
        Observation queuedC;
        Pending pendingC;
        try
        {
            var reached = await Task.WhenAny(f.Work.Entered.Task, drive).WaitAsync(f.Token);
            if (reached == drive) await drive;
            Assert.True(f.Work.Entered.Task.IsCompletedSuccessfully, "First protected work must enter before queuing the competitor.");
            c = await f.StartAsync(setup, "c", 1);
            await f.DriveToQueuedAsync(setup, c);
            queuedC = await f.ReadAsync(setup, c);
            pendingC = RequirePending(queuedC);
            Assert.Equal(new[] { aTicket.TicketId, firstTicket.TicketId }.Order(), queuedC.Pool.HeldTickets.Select(row => row.TicketId).Order());
            Assert.DoesNotContain(queuedC.Pool.HeldTickets, row => row.HolderInstanceId.Equals(c));
            Assert.Single(f.Work.For(b));
            AssertConfirmed(await f.ReadAsync(setup, b), first, firstTicket);
        }
        finally
        {
            f.Work.Release.TrySetResult();
            await drive;
        }

        await f.RequireBusinessWaitAsync(setup, b, "b-0");
        var cReserved = new TaskCompletionSource<DurableResourceLeaseCommitBarrierFact>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeB = Signal();
        var captured = 0;
        setup.Log.ReleasePostCommit = () => resumeB.TrySetResult();
        setup.Log.AfterPostCommit = async (fact, _) =>
        {
            if (fact.Barrier != DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted ||
                !fact.InstanceId.Equals(c) || fact.Generation != pendingC.Owner.Generation ||
                fact.ObligationId != pendingC.Owner.ObligationId || fact.FiberOccurrence != pendingC.Owner.FiberOccurrence ||
                fact.ScopeOccurrence != pendingC.Owner.ScopeOccurrence || fact.LeaseProtectionToken.Value != pendingC.Owner.ProtectionToken ||
                Interlocked.CompareExchange(ref captured, 1, 0) != 0) return;
            cReserved.TrySetResult(fact);
            // The commit is complete. Only the controller or fixture deadline may open this gate.
            await resumeB.Task.WaitAsync(f.Token);
        };
        async Task FinishBAsync()
        {
            await f.ReportAsync(setup, b);
            await f.DriveToQueuedAsync(setup, b);
        }
        var finishB = FinishBAsync();
        ResourcePoolTicket cTicket;
        Exception? controllerError = null;
        try
        {
            var reached = await Task.WhenAny(cReserved.Task, finishB).WaitAsync(f.Token);
            if (reached == finishB) await finishB;
            Assert.True(cReserved.Task.IsCompletedSuccessfully, "P05.CBeforeB2: B must yield after C's native reservation.");
            var fact = await cReserved.Task;
            Assert.Equal(Fixture.Partition, fact.PartitionId);
            var promotedC = await f.ReadAsync(setup, c);
            cTicket = Ticket(promotedC.Pool, c);
            AssertPromotion(queuedC, promotedC, pendingC, cTicket);
            Assert.Equal(queuedC.W.Value, fact.WorkflowVersion);
            Assert.Equal(promotedC.G, fact.GovernanceVersion);
            var releasedB = await f.ReadAsync(setup, b);
            // The governance commit has transferred the slot to C. B cannot publish its
            // workflow release until the barrier returns and it consumes that exact receipt.
            Assert.Empty(releasedB.History.OfType<WorkflowResourcePoolReleasedEvent>());
            var closing = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(releasedB.Checkpoint.Payload)
                .OwnedObligations, row => row.ProtectionToken == first.Owner.ProtectionToken);
            var intent = Assert.IsType<DurableLeaseSettlement>(closing.Settlement);
            using var governance = JsonDocument.Parse(releasedB.Governance);
            var receipt = Assert.Single(governance.RootElement.GetProperty("State").GetProperty("ReleaseEvidence")
                .EnumerateArray(), row => row.GetProperty("ProtectionToken").GetString() == first.Owner.ProtectionToken);
            AssertOwner(receipt.GetProperty("OriginalGrant"), first.Owner);
            AssertStoredTicket(Assert.Single(receipt.GetProperty("ReleasedTickets").EnumerateArray()), firstTicket);
            var disposition = receipt.GetProperty("Disposition");
            Assert.Equal("Close", disposition.GetProperty("Purpose").GetString());
            Assert.Equal(intent.IntentId, disposition.GetProperty("Intent").GetProperty("IntentId").GetGuid());
            Assert.Empty(releasedB.Checkpoint.RuntimeState.ActiveWaits);
            Assert.DoesNotContain(releasedB.Pool.QueuedWaiters, row => row.HolderInstanceId.Equals(b));
            Assert.Equal(new[] { aTicket.TicketId, cTicket.TicketId }.Order(), releasedB.Pool.HeldTickets.Select(row => row.TicketId).Order());
            setup.Log.Write("c-reserved-before-b2", new { fact, B = releasedB.W.Value, C = promotedC.W.Value });
            await f.DriveToWaitAsync(driver, c, "c-0");
            await f.RequireBusinessWaitAsync(driver, c, "c-0");
            await f.RequireBusinessWaitAsync(setup, a, "a-0");
            var parkedC = await f.ReadAsync(setup, c);
            Assert.Equal(cTicket, Ticket(parkedC.Pool, c));
            Assert.Equal(aTicket, Ticket(parkedC.Pool, a));
            AssertConfirmed(parkedC, pendingC, cTicket);
            var beforeB2 = await f.ReadAsync(setup, b);
            Assert.Equal(releasedB.W, beforeB2.W);
            Assert.False(finishB.IsCompleted);
            Assert.Single(beforeB2.History.OfType<WorkflowResourcePoolQueuedEvent>());
            Assert.Empty(beforeB2.Checkpoint.RuntimeState.ActiveWaits);
            Assert.DoesNotContain(beforeB2.Pool.QueuedWaiters, row => row.HolderInstanceId.Equals(b));
            setup.Log.Write("c-business-wait-before-b2", new { correlation = "c-0", ticket = cTicket, B = beforeB2.W.Value, sequence = NextSequence() });
        }
        catch (Exception error) { controllerError = error; throw; }
        finally
        {
            try { setup.Log.Write("resume-b-to-second-queue", new { sequence = NextSequence() }); }
            finally
            {
                resumeB.TrySetResult();
                setup.Log.AfterPostCommit = null;
                try { await finishB; }
                catch (Exception actorError) when (controllerError is not null && !ReferenceEquals(controllerError, actorError))
                { throw new AggregateException("P05 controller and B actor failed.", controllerError, actorError); }
            }
        }
        await f.DrainSetupAsync(setup);
        var queued = await f.ReadAsync(setup, b);
        var current = RequirePending(queued);
        Assert.Equal(cTicket, Ticket(queued.Pool, c));
        Assert.Equal(aTicket, Ticket(queued.Pool, a));
        Assert.Equal(firstTicket, Assert.Single(Assert.Single(queued.Acquired).Tickets));
        Assert.Equal(firstTicket, Assert.Single(Assert.Single(queued.History.OfType<WorkflowResourcePoolReleasedEvent>()).Tickets));
        AssertBody(f.Work.For(b), first, "first-activation", firstTicket);
        Assert.Equal(first.Owner.InstanceId, current.Owner.InstanceId);
        Assert.NotEqual(first.Owner.ObligationId, current.Owner.ObligationId);
        Assert.NotEqual(first.Owner.HolderKey, current.Owner.HolderKey);
        Assert.NotEqual(first.Owner.ProtectionToken, current.Owner.ProtectionToken);
        var settled = await f.RequireNoContinueAsync(setup, b);
        var blockerA = await f.ReadAsync(setup, a);
        var blockerC = await f.ReadAsync(setup, c);

        var hint = await f.RootAsync("current-hint", b, holdBefore: true, holdAfter: true);
        await f.ResizeAsync(hint, 3);
        var promoted = await f.ReadAsync(setup, b);
        Assert.Equal(aTicket, Ticket(promoted.Pool, a));
        Assert.Equal(cTicket, Ticket(promoted.Pool, c));
        Assert.Equal(blockerA.Checkpoint.Payload, (await f.ReadAsync(setup, a)).Checkpoint.Payload);
        Assert.Equal(blockerC.Checkpoint.Payload, (await f.ReadAsync(setup, c)).Checkpoint.Payload);
        var currentTicket = Ticket(promoted.Pool, b);
        AssertPromotion(queued, promoted, current, currentTicket);
        var currentHint = hint.RequireHint();
        Assert.Equal(current.Owner, currentHint);
        Assert.Equal(settled, await f.RequireNoContinueAsync(setup, b));
        await AssertReplayAsync(f, setup, b, oldHint, "stale-hint", "P05.StaleHintNoActivation");
        Assert.Equal(settled, await f.RequireNoContinueAsync(setup, b));

        var sweep = await f.RootAsync("competing-sweep", b, holdBefore: true);
        // The two actors cannot prepare under simultaneous live grants. Freeze
        // the sweep's provider call, then transfer its unchanged position.
        await sweep.StartAsync(SweepService);
        var loser = await RequireProposalAsync(sweep, sweep.Log.Sweep.Task, "P05.CompetingSweepProposed", f.Token);
        var old = Assert.IsType<ExecutionGrant>(loser.Owner);
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(sweep.Probe.Native);
        Assert.True(await authority.UpdateAuthorityAsync(b.Value, (row, now) => row.Owns(old, now), f.Token));
        Assert.Null(await authority.UpdateAuthorityAsync(b.Value,
            (row, now) => row.Take(Guid.NewGuid(), Fixture.Partition.Value, now, InstanceControl.None), f.Token));
        await InstanceOwnerTests.ExpireOwnerAsync(sweep.Probe.Native, b, f.Token);
        await hint.StartAsync(PumpService);
        var winner = await RequireProposalAsync(hint, hint.Log.InboxDiscovered.Task, "P05.CurrentHintProposed", f.Token);
        var next = Assert.IsType<ExecutionGrant>(winner.Owner);
        Assert.True(next.Epoch > old.Epoch);
        Assert.NotEqual(old.Boot, next.Boot);
        Assert.False(await authority.UpdateAuthorityAsync(b.Value, (row, now) => row.Release(old, now, false), f.Token));
        Assert.True(await authority.UpdateAuthorityAsync(b.Value, (row, now) => row.Owns(next, now), f.Token));
        var winningContinue = AssertCandidate(winner, queued.W, current, currentTicket);
        var losingContinue = AssertCandidate(loser, queued.W, current, currentTicket);
        Assert.NotEqual(winningContinue.OutboxRecordId, losingContinue.OutboxRecordId);
        Assert.NotEqual(winner.Events.OfType<WorkflowResourcePoolAcquiredEvent>().Single().CommandId,
            loser.Events.OfType<WorkflowResourcePoolAcquiredEvent>().Single().CommandId);
        Assert.Equal(2, f.Work.For(b).Length);

        hint.Probe.Forward.TrySetResult();
        var won = await hint.Probe.Returned.Task.WaitAsync(f.Token);
        Assert.True(won.IsSuccess, won.IsFailure ? won.Error.Message : null);
        await f.AssertCommittedAsync(setup, b, winner, winningContinue, won.Value.NewVersion, 2, settled);

        sweep.Probe.Forward.TrySetResult();
        var lost = await sweep.Probe.Returned.Task.WaitAsync(f.Token);
        Assert.True(lost.IsFailure);
        Assert.Equal(InstanceAuthority.Conflict().Error.Message, lost.Error.Message);
        // The winner is still held just after its provider commit. Isolate the
        // version check on the actual losing proposal under its live successor.
        var versionOnly = await sweep.Probe.Native.AppendAsync(loser with { Owner = next }, f.Token);
        var conflict = EventStoreConflict.ExpectedVersionMismatch(loser.ExpectedVersion, won.Value.NewVersion);
        Assert.True(versionOnly.IsFailure);
        Assert.IsType(conflict.Error.GetType(), versionOnly.Error);
        Assert.Equal(conflict.Error.Message, versionOnly.Error.Message);
        sweep.Log.Write("superseded-sweep", new { old = old.Epoch, current = next.Epoch,
            stale = lost.Error.Message, version = versionOnly.Error.Message });
        await sweep.Log.Sweep.Task.WaitAsync(f.Token);
        await sweep.StopAsync();
        await f.AssertCommittedAsync(setup, b, winner, winningContinue, won.Value.NewVersion, 2, settled);
        (await f.ReadNativeOutboxAsync(setup)).RequireAbsent(losingContinue.OutboxRecordId);
        Assert.Empty(hint.Outbox.Claims);

        await AssertReplayAsync(f, setup, b, currentHint, "duplicate-hint", "P05.DuplicateHintNoActivation");
        Assert.Equal(2, f.Work.For(b).Length);
        hint.Probe.Resume.TrySetResult();
        await f.AssertBodyAsync(hint, b, "b", 1, current, currentTicket, winningContinue);
        await hint.StopAsync();
        AssertConfirmed(await f.ReadAsync(setup, b), current, currentTicket);
        Assert.Single(hint.Probe.Appends);
        Assert.Single(sweep.Probe.Appends);
        await f.CompleteAsync(setup, b, 2);
        await f.AssertReleasedAsync(setup, b, [firstTicket, currentTicket]);
        var final = f.Work.For(b);
        Assert.Equal(new[] { 0, 0, 1, 1 }, final.Select(row => row.Iteration));
        AssertBody(final[..2], first, "first-activation", firstTicket);
        AssertBody(final[2..], current, "current-hint", currentTicket);
        Assert.Equal(1, f.Work.InvocationCount(b, 0));
        Assert.Equal(1, f.Work.InvocationCount(b, 1));
    }

    private static async Task AssertReplayAsync(Fixture f, Root reader, InstanceId instance, DurableResourceLeaseOwner saved,
        string rootName, string assertion)
    {
        var actor = await f.RootAsync(rootName, instance);
        var before = await f.ReadAsync(reader, instance);
        var entries = f.Work.For(instance);
        var outbox = await f.ReadNativeOutboxAsync(reader);
        await actor.ReplayAsync(saved);
        Assert.Contains(actor.Probe.Reads, row => row.InstanceId.Equals(instance) && row.StreamVersion == before.W &&
            row.Payload.SequenceEqual(before.Checkpoint.Payload));
        var after = await f.ReadAsync(reader, instance);
        Assert.True(actor.Probe.Appends.IsEmpty && before.W == after.W,
            $"{assertion}: replay must leave the current checkpoint and acquisition unchanged. " +
            $"Actual proposals {actor.Probe.Appends.Count}, W {before.W.Value} to {after.W.Value}.");
        Assert.Equal(before.Checkpoint.Payload, after.Checkpoint.Payload);
        Assert.Equal(before.History.Select(row => row.EventId), after.History.Select(row => row.EventId));
        Assert.Equal(before.G, after.G);
        Assert.Equal(before.Governance, after.Governance);
        Assert.Equal(entries, f.Work.For(instance));
        Assert.Equal(outbox.Rows, (await f.ReadNativeOutboxAsync(reader)).Rows);
        Assert.Empty(actor.Outbox.Claims);
        await actor.DisposeAsync();
    }
}
