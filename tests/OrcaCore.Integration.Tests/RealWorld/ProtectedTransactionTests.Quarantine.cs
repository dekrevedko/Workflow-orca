using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Integration.Tests.RealWorld;

public sealed partial class ProtectedTransactionTests
{
    [Fact]
    [Trait("KnownIssue", "77")]
    public async Task Issue77_UnprovenRollbackHoldsBothTicketsUntilVerifiedStopDrainsSuccessor()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data) { GateRollback = true };
        await ledger.Initialize(ct);
        await using var cluster = new RecoveryWorkers<Posting, int>(database, Definition(),
            Configure(ledger), Pools(1));
        var first = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var start = cluster.StartAsync(first, new("unproven", 1, 125, "abort-after-sql"), "unproven", ct);
        Attempt initial;
        DurableResourceLeaseObligationSnapshot before;
        try
        {
            // Observe the original tickets while the first transaction is still open.
            if (await Task.WhenAny(start, ledger.Entered.Task).WaitAsync(ct) == start) await start;
            await ledger.Entered.Task.WaitAsync(ct);
            initial = Assert.Single(ledger.Attempts);
            before = Assert.IsType<DurableResourceLeaseObligationSnapshot>(await Diagnostics(peer).GetAsync(initial.Token, ct));
            Assert.Equal(2, before.Tickets.Count);
            Assert.False(ledger.IsSettled(initial.Token));
        }
        finally { ledger.FinishPosting.TrySetResult(); }
        var parent = await start;
        Assert.Equal(1, await parent.WaitForOutputAsync(ct));
        var held = await Diagnostics(peer).GetAsync(initial.Token, ct);
        Assert.NotNull(held);
        Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, held.Status);
        Assert.Equal(before.Tickets, held.Tickets);
        Assert.Equal(2, ledger.Attempts.Count);
        Assert.All(ledger.Attempts, a =>
        {
            Assert.Equal(initial.Token, a.Token);
            Assert.Equal(initial.Operation, a.Operation);
        });
        var successor = await cluster.StartAsync(peer, new("next", 2, 200, "hold"), "next", ct);
        var management = first.Services.GetRequiredService<IDurableResourcePoolManagement>();
        while (true)
        {
            var pools = await management.ListAsync(ct);
            Assert.Equal(2, pools.Count);
            if (pools.All(p => p.ReservedUnits == 1 && p.QueuedRequestCount == 1)) break;
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        }
        Assert.Null((await successor.GetSnapshotAsync(ct)).CompletedAt);
        Assert.DoesNotContain(ledger.Attempts, a => a.Reference == "next");
        Assert.Equal(1L, (await ledger.Read(ct)).Receipts);
        // The ledger owns every effect and observes disposal of every token-bound transaction.
        Assert.True(ledger.IsSettled(initial.Token));
        Assert.Empty(ledger.Overlaps);
        var proof = StopConfirmationId.Create("verified-exact-stop");
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await Recovery(peer).ConfirmProtectedWorkStoppedAsync(initial.Token, proof, ct));
        Assert.Equal(1, await successor.WaitForOutputAsync(ct));
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            await Recovery(first).ConfirmProtectedWorkStoppedAsync(initial.Token, proof, ct));
        var stored = await ledger.Read(ct);
        Assert.Equal(2L, stored.Receipts);
        Assert.Equal(125, stored.Balances[0]);
        Assert.Equal(200, stored.Balances[1]);
        Assert.Single(ledger.Attempts, a => a.Reference == "next");
        await AssertReserved(peer, 0, ct);
        Assert.All(await management.ListAsync(ct), p => Assert.Equal(0, p.QueuedRequestCount));
    }
}
