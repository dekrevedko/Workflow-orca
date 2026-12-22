using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.ProviderCertification;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Integration.Tests.RealWorld;

public sealed partial class ProtectedTransactionTests
{
    [Fact]
    public async Task CancelDuringVerifiedRollbackBackoffReleasesBothPoolsWithoutRedispatch()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data) { Evidence = new(database.Data) };
        await ledger.Initialize(ct);
        await using var cluster = new RecoveryWorkers<Posting, int>(database, Definition(TimeSpan.FromMinutes(2)),
            ConfigureWithEvidence<BookPosting>(ledger), Pools(1));
        var first = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, new("cancel-after-rollback", 1, 4900, "abort-after-sql"),
            "cancel-after-rollback", ct);
        while (ledger.Attempts.IsEmpty) await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
        var original = Assert.Single(ledger.Attempts);
        while ((await ReadCheckpointAsync(original.Instance, ct)).Item2.Fibers.Single().RetryNotBefore is null)
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
        await cluster.RemoveAsync(first);
        var replacement = await cluster.AddAsync(ct);
        var remote = await cluster.ReopenAsync(replacement, instance.InstanceId, ct);
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await remote.RequestCancellationAsync(ct));
        // The replacement worker may still be settling the accepted cancellation.
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await Terminal(remote, ct)).Status);
        await AssertReserved(replacement, 0, ct);
        Assert.Single(ledger.Attempts);
        Assert.Equal(0, (await ledger.Read(ct)).Receipts);
    }

    [Theory]
    [Trait("KnownIssue", "77")]
    [InlineData("abort-after-sql", false, false)]
    [InlineData("abort-after-sql", false, true)]
    [InlineData("abort-after-sql", true, false)]
    [InlineData("abort-after-sql", true, true)]
    [InlineData("ack-lost", false, false)]
    [InlineData("ack-lost", false, true)]
    [InlineData("ack-lost", true, false)]
    [InlineData("ack-lost", true, true)]
    [InlineData("escaped-send", false, false)]
    [InlineData("escaped-send", true, true)]
    public async Task Issue77_RetryDispositionFollowsTheTransactionAcrossWorkers(string mode, bool delay, bool replace)
    {
        using var budget = Budget();
        var ct = budget.Token;
        var proof = new ProtectedEvidenceStore(database.Data);
        var ledger = new BankLedger(database.Data) { Evidence = proof };
        await ledger.Initialize(ct);
        var gate = new ProtectedRetryGate(() => ledger.Attempts.Count == 1);
        var definition = Definition(delay ? TimeSpan.FromSeconds(2) : TimeSpan.Zero);
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, services =>
        {
            var worker = Guid.NewGuid();
            Configure(ledger)(services);
            proof.Register<BookPosting>(services);
            services.AddTransient(_ => new BookPosting(ledger, worker));
            gate.Register(services);
        }, Pools(1));
        var first = await cluster.AddAsync(ct);
        if (replace)
            foreach (var pump in first.Services.GetServices<IHostedService>().OfType<BackgroundService>())
                await pump.StopAsync(ct);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var start = cluster.StartAsync(first, new("placement", 1, 4900, mode), "placement", caller.Token);
        Attempt original;
        DurableResourceLeaseObligationSnapshot held;
        try
        {
            if (await Task.WhenAny(start, gate.Reached).WaitAsync(ct) == start) await start;
            Assert.Equal(delay ? "Suspended" : "PolicyBoundary", await gate.Reached.WaitAsync(ct));
            original = Assert.Single(ledger.Attempts);
            held = Assert.IsType<DurableResourceLeaseObligationSnapshot>(await Diagnostics(first).GetAsync(original.Token, ct));
            Assert.Equal(2, held.Tickets.Count);
            await AssertReserved(first, 1, ct);
            var (version, checkpoint) = await ReadCheckpointAsync(original.Instance, ct);
            var fiber = Assert.Single(checkpoint.Fibers);
            Assert.Equal(2, fiber.RetryAttempt);
            Assert.False(fiber.AttemptInFlight);
            Assert.Equal(original.Operation, fiber.LogicalOperationKey);
            Assert.NotNull(fiber.RetryNotBefore);
            var atElection = await ledger.Read(ct);
            Assert.Equal(mode == "ack-lost" ? 1L : 0L, atElection.Receipts);
            Assert.Equal((mode == "abort-after-sql" ? 1 : 0, mode == "escaped-send" ? 1 : 0),
                await proof.CountsAsync(ct));
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Retry v{version} operation {original.Operation} token {held.ProtectionToken.Value} phase {held.Status} " +
                $"tickets {string.Join(",", held.Tickets.Select(t => $"{t.TicketId}/{t.ProviderGeneration}"))}");
            // Stop only the initiating call at the committed boundary. No workflow cancellation.
            if (replace && !delay) caller.Cancel();
        }
        finally { gate.Resume(); }

        if (replace && !delay) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        else await start;
        var owner = first;
        if (replace)
        {
            await cluster.RemoveAsync(first);
            owner = await cluster.AddAsync(ct);
        }
        var remote = await cluster.ReopenAsync(owner, original.Instance, ct);
        Assert.Equal(1, await remote.WaitForOutputAsync(ct));
        var workers = ledger.Workers.ToArray();
        Assert.Equal(2, workers.Length);
        Assert.Equal(replace, workers[0] != workers[1]);
        Assert.Equal(new[] { original, original with { Number = 2 } }, ledger.Attempts.ToArray());
        var stored = await ledger.Read(ct);
        Assert.Equal(1L, stored.Receipts);
        Assert.Equal(4900, stored.Balances[0]);
        var settled = await Diagnostics(owner).GetAsync(original.Token, ct);
        var clean = mode == "abort-after-sql";
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Final v{(await ReadCheckpointAsync(original.Instance, ct)).Version} workers {workers[0]} {workers[1]} phase {settled?.Status}");
        if (clean)
        {
            Assert.True(settled is null or { Status: DurableResourceLeaseObligationStatus.Released });
            await AssertReserved(owner, 0, ct);
        }
        else
        {
            Assert.NotNull(settled);
            Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, settled.Status);
            Assert.Equal(held.Tickets, settled.Tickets);
            await AssertReserved(owner, 1, ct);
        }
        Assert.Equal(clean ? DurableResourceLeaseObligationStatus.Held : DurableResourceLeaseObligationStatus.AmbiguousHeld,
            held.Status);
    }

    private static void AssertParentDisposition(BankLedger ledger, Attempt posting,
        (long Version, DurableExecutionEnvelopeV2 Envelope) admission, Guid? intent = null, long closingVersion = 0)
    {
        var original = Assert.Single(admission.Envelope.OwnedObligations, o => o.ProtectionToken == posting.Token.Value);
        Assert.Single(admission.Envelope.Fibers, f => f.AttemptInFlight && f.LogicalOperationKey == posting.Operation);
        Assert.Equal("Held", original.LeasePhase);
        Assert.Equal(2, original.LeaseTickets.Count);
        var observation = Assert.Single(ledger.ParentReads);
        Assert.True(observation.Version > Math.Max(admission.Version, closingVersion));
        var parent = DurableExecutionEnvelopeV2.Deserialize(observation.Workflow);
        var retained = Assert.Single(parent.OwnedObligations, o => o.ObligationId == original.ObligationId);
        Assert.Equal(original.ProtectionToken, retained.ProtectionToken);
        Assert.Equal(intent is null ? "Quarantined" : "Released", retained.LeasePhase);
        Assert.Equal(original.LeaseTickets, retained.LeaseTickets);
        using var document = JsonDocument.Parse(observation.Governance);
        var state = document.RootElement.GetProperty("State");
        var receipts = state.GetProperty("ReleaseEvidence").EnumerateArray().ToArray();
        var tickets = state.GetProperty("Tickets");
        if (intent is null)
        {
            Assert.NotNull(retained.LeaseQuarantinedAt);
            Assert.Empty(receipts);
        }
        else
        {
            Assert.Empty(tickets.EnumerateArray());
            var receipt = Assert.Single(receipts);
            Assert.Equal(posting.Token.Value, receipt.GetProperty("ProtectionToken").GetString());
            var disposition = receipt.GetProperty("Disposition");
            Assert.Equal("Close", disposition.GetProperty("Purpose").GetString());
            Assert.Equal(closingVersion, disposition.GetProperty("WorkflowVersion").GetInt64());
            Assert.Equal(intent.Value, disposition.GetProperty("Intent").GetProperty("IntentId").GetGuid());
            tickets = receipt.GetProperty("ReleasedTickets");
        }
        Assert.Equal(2, tickets.GetArrayLength());
        foreach (var ticket in original.LeaseTickets)
        {
            var row = Assert.Single(tickets.EnumerateArray(), r => r.GetProperty("TicketId").GetString() == ticket.TicketId);
            Assert.Equal(posting.Token.Value, row.GetProperty("ProtectionToken").GetString());
            Assert.Equal(ticket.PoolName, row.GetProperty("PoolName").GetString());
            Assert.Equal(ticket.ProviderGeneration, row.GetProperty("ProviderGeneration").GetInt64());
            Assert.Equal(ticket.Units, row.GetProperty("Units").GetInt32());
        }
        var close = intent is null ? "quarantine" : $"close W{closingVersion} intent {intent}";
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Admission W{admission.Version}, {close}, parent W{observation.Version} " +
            $"G{observation.Sequence} {retained.LeasePhase} token {posting.Token.Value} " +
            $"tickets {string.Join(",", retained.LeaseTickets.Select(t => $"{t.TicketId}/{t.ProviderGeneration}"))}");
    }

    private async Task<(long Version, DurableExecutionEnvelopeV2 Envelope)> ReadCheckpointAsync(
        InstanceId instance, CancellationToken token)
    {
        await using var command = database.Data.CreateCommand(
            "select stream_version, payload from orcacore_checkpoints where instance_id=$1");
        command.Parameters.AddWithValue(instance.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        return (reader.GetInt64(0), DurableExecutionEnvelopeV2.Deserialize(reader.GetFieldValue<byte[]>(1)));
    }
}
