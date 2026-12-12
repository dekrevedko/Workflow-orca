using System.Data.Common;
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
        await f.DriveToWaitAsync(setup, a);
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
        var drive = f.DriveToWaitAsync(driver, b);
        InstanceId c;
        try
        {
            var reached = await Task.WhenAny(f.Work.Entered.Task, drive).WaitAsync(f.Token);
            if (reached == drive) await drive;
            Assert.True(f.Work.Entered.Task.IsCompletedSuccessfully, "First protected work must enter before queuing the competitor.");
            c = await f.StartAsync(setup, "c", 1);
            await f.DriveToQueuedAsync(setup, c);
            Assert.Single(f.Work.For(b));
            AssertConfirmed(await f.ReadAsync(setup, b), first, firstTicket);
        }
        finally
        {
            f.Work.Release.TrySetResult();
            await drive;
        }

        await f.ReportAsync(setup, b);
        await f.DriveToQueuedAsync(setup, b);
        await f.DriveToWaitAsync(setup, c);
        await f.DrainSetupAsync(setup);
        var queued = await f.ReadAsync(setup, b);
        var current = RequirePending(queued);
        var cTicket = Ticket(queued.Pool, c);
        Assert.Equal(aTicket, Ticket(queued.Pool, a));
        Assert.Equal(firstTicket, Assert.Single(Assert.Single(queued.Acquired).Tickets));
        Assert.Equal(firstTicket, Assert.Single(Assert.Single(queued.History.OfType<WorkflowResourcePoolReleasedEvent>()).Tickets));
        AssertBody(f.Work.For(b), first);
        Assert.Equal(first.Owner.InstanceId, current.Owner.InstanceId);
        Assert.NotEqual(first.Owner.ObligationId, current.Owner.ObligationId);
        Assert.NotEqual(first.Owner.HolderKey, current.Owner.HolderKey);
        Assert.NotEqual(first.Owner.ProtectionToken, current.Owner.ProtectionToken);
        await f.RequireNoContinueAsync(setup);

        var hint = await f.RootAsync("current-hint", b, holdBefore: true, holdAfter: true);
        await f.ResizeAsync(hint, 3);
        var promoted = await f.ReadAsync(setup, b);
        Assert.Equal(aTicket, Ticket(promoted.Pool, a));
        Assert.Equal(cTicket, Ticket(promoted.Pool, c));
        var currentTicket = Ticket(promoted.Pool, b);
        AssertPromotion(queued, promoted, current, currentTicket);
        var currentHint = hint.RequireHint();
        Assert.Equal(current.Owner, currentHint);
        await f.RequireNoContinueAsync(setup);
        await AssertReplayAsync(f, setup, b, oldHint, "stale-hint", "P05.StaleHintNoActivation");
        await f.RequireNoContinueAsync(setup);

        var sweep = await f.RootAsync("competing-sweep", b, holdBefore: true);
        await hint.StartAsync(PumpService);
        await sweep.StartAsync(SweepService);
        var proposals = await Task.WhenAll(
            RequireProposalAsync(hint, hint.Log.InboxDiscovered.Task, "P05.CurrentHintProposed", f.Token),
            RequireProposalAsync(sweep, sweep.Log.Sweep.Task, "P05.CompetingSweepProposed", f.Token));
        var winner = proposals[0];
        var loser = proposals[1];
        var winningContinue = AssertCandidate(winner, queued.W, current, currentTicket);
        var losingContinue = AssertCandidate(loser, queued.W, current, currentTicket);
        Assert.NotEqual(winningContinue.OutboxRecordId, losingContinue.OutboxRecordId);
        Assert.NotEqual(winner.Events.OfType<WorkflowResourcePoolAcquiredEvent>().Single().CommandId,
            loser.Events.OfType<WorkflowResourcePoolAcquiredEvent>().Single().CommandId);
        Assert.Equal(2, f.Work.For(b).Length);

        hint.Probe.Forward.TrySetResult();
        var won = await hint.Probe.Returned.Task.WaitAsync(f.Token);
        Assert.True(won.IsSuccess, won.IsFailure ? won.Error.Message : null);
        await f.AssertCommittedAsync(setup, b, winner, winningContinue, won.Value.NewVersion, 2);

        sweep.Probe.Forward.TrySetResult();
        var lost = await sweep.Probe.Returned.Task.WaitAsync(f.Token);
        var conflict = EventStoreConflict.ExpectedVersionMismatch(loser.ExpectedVersion, won.Value.NewVersion);
        Assert.True(lost.IsFailure);
        Assert.IsType(conflict.Error.GetType(), lost.Error);
        Assert.Equal(conflict.Error.Message, lost.Error.Message);
        await sweep.Log.Sweep.Task.WaitAsync(f.Token);
        await sweep.StopAsync();
        await f.AssertCommittedAsync(setup, b, winner, winningContinue, won.Value.NewVersion, 2);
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
        AssertBody(final[..2], first);
        AssertBody(final[2..], current);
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
