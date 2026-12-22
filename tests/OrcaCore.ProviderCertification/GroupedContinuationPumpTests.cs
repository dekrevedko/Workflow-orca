using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-683")]
public sealed class GroupedContinuationPumpTests
{
    [Fact]
    public async Task SevenBlockedWorkersKeepTheirExtrasWhileOneSlotRefillsThroughSixteen()
    {
        await using var host = new ContinuationHost(8, grouping: new(8, 3, 4, 8), advertise: true);
        await SeedAsync(host, 1, 2);
        await SeedAsync(host, 2, 2);
        await host.StartAsync();
        Assert.Equal([1, 2], (await NextAsync(host, 2)).Order());
        Assert.Equal(6, host.Claims.Active.Count);
        Assert.Equal(6, host.Pump.AvailableWorkers);
        Assert.Equal(0, host.Pump.AvailableExtras);
        for (var value = 3; value <= 16; value++) await SeedAsync(host, value, 2);
        await host.SweepAsync();
        Assert.Equal(Enumerable.Range(3, 6), (await NextAsync(host, 6)).Order());
        for (var value = 8; value <= 16; value++)
        {
            if (value > 8) Assert.Equal(value, await host.Step.NextAsync(host.Token));
            Assert.Equal(12, host.Claims.Active.Count);
            Assert.Equal(0, host.Pump.AvailableWorkers);
            Assert.Equal(0, host.Pump.AvailableExtras);
            if (value != 16) host.Step.Release(value);
        }
        Assert.Equal(Enumerable.Range(1, 16), host.Step.Entries.Order());
        Assert.Equal(new ContinuationClaimBudget(8, 4, 3), host.Claims.Requests.First().Grouping);
        Assert.All(host.Claims.Requests.Skip(1), request =>
        {
            Assert.Equal(0, request.Grouping!.Extras);
            Assert.Equal(request.MaxCount, request.Grouping.Workers);
        });
        var stop = host.StopAsync();
        host.Step.ReleaseAll();
        await stop.WaitAsync(host.Token);
        Assert.Empty(host.Claims.Active);
        Assert.Equal(8, host.Pump.AvailableWorkers);
        Assert.Equal(4, host.Pump.AvailableExtras);
    }

    [Fact]
    public async Task OneRowReadsStopWhenTwoBusyOwnersRepeatedlyYieldWithoutProgress()
    {
        await using var host = new ContinuationHost(3, grouping: new(3, 1, 0, 1), advertise: true);
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(host.Store);
        var ids = new[] { await host.AdmitAsync(1), await host.AdmitAsync(2) };
        // Leave exactly one wake per key to force A/B/A/B turn rotation.
        var request = host.Request() with { MaxCount = 6, Grouping = new(2, 4, 3) };
        var seed = await host.Outbox.ClaimAsync(request, host.Token);
        foreach (var id in ids)
        {
            var rows = seed.Where(row => row.WorkerInstanceId == id.Value).ToArray();
            Assert.NotEmpty(rows);
            foreach (var row in rows.Skip(1))
                Assert.True(await host.Outbox.MarkAsync(row.OutboxRecordId, row.DispatchAttempt,
                    OutboxRecordState.Dispatched, host.Token));
            Assert.True(await host.Outbox.ReleaseAsync(rows[0].OutboxRecordId, rows[0].DispatchAttempt, host.Token));
            Assert.NotNull(await authority.UpdateAuthorityAsync(id.Value, (row, now) =>
                row.Take(Guid.NewGuid(), "drain", now, InstanceControl.None, driving: true), host.Token));
        }
        var pair = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Keep the first visit active until the scheduler enters its second read.
        host.Claims.AllowSettlement = secondRead.Task.WaitAsync(host.Token);
        host.Claims.BeforeRead = async _ =>
        {
            var count = host.Claims.Requests.Count;
            if (count == 1) return;
            secondRead.TrySetResult();
            // Keep this read open until the preceding visit has returned its permit.
            while (host.Pump.AvailableWorkers < 2)
            {
                host.Token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            if (count == 2) pair.TrySetResult();
            if (count > 3)
            {
                spin.TrySetResult();
                throw new IOException("Unbounded refill without a discovery tick.");
            }
        };
        await host.StartAsync();
        await pair.Task.WaitAsync(host.Token);
        while (host.Pump.AvailableWorkers != 3)
        {
            host.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
        Assert.NotSame(spin.Task, await Task.WhenAny(spin.Task, Task.Delay(TimeSpan.FromMilliseconds(150), TimeProvider.System, host.Token)));
        Assert.InRange(host.Claims.Requests.Count, 2, 3);
        Assert.Empty(host.Step.Entries);
        Assert.Empty(host.Claims.Active);
        host.Claims.BeforeRead = null;
        var previous = host.Claims.Requests.Count;
        await host.SweepAsync();
        while (host.Claims.Requests.Count == previous)
        {
            host.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    [Fact]
    public async Task OneRowReadsImmediatelyRefillWhileFirstWorkerIsBlocked()
    {
        await using var host = new ContinuationHost(2, grouping: new(2, 3, 2, 1), advertise: true);
        await host.AdmitAsync(1);
        await host.AdmitAsync(2);
        await host.StartAsync();
        Assert.Equal([1, 2], (await NextAsync(host, 2)).Order());
        Assert.Equal([1, 1], host.Claims.Limits);
        Assert.All(host.Claims.Requests, request => Assert.Equal(new ContinuationClaimBudget(1, 0, 3), request.Grouping));
        Assert.Equal(2, host.Pump.AvailableExtras);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FallbackReleasesDuplicateBeforeDispatchAndOffersFreeWorkerToPeer(bool recovery)
    {
        await using var host = new ContinuationHost(2, grouping: new(2, 3, 2, 8));
        var held = recovery ? (await host.ExpireAsync(2)).Held : null;
        await SeedAsync(host, 1, 1);
        // The decorator mimics an ordinary reader returning [A, A]. The pump
        // cannot see its underlying store or request more than two records.
        host.Claims.Select = request => host.Claims.Requests.Count == 1
            ? request with { Grouping = new(1, 1, 2) } : request;
        await host.StartAsync();
        Assert.Equal(1, await host.Step.NextAsync(host.Token));
        Assert.Equal(2, host.Claims.Deliveries.Count);
        Assert.Single(host.Claims.Active);
        Assert.Equal(host.Claims.Deliveries.Last().OutboxRecordId, Assert.Single(host.Claims.Releases).Id);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.Equal(2, host.Pump.AvailableExtras);
        if (recovery) host.Clock.Inner.Advance(TimeSpan.FromSeconds(5));
        else
        {
            await host.AdmitAsync(2);
            await host.SweepAsync();
        }
        Assert.Equal(2, await host.Step.NextAsync(host.Token));
        Assert.Equal(0, host.Pump.AvailableWorkers);
        Assert.All(host.Claims.Requests, request => Assert.Null(request.Grouping));
        Assert.Equal(2, host.Claims.Limits.First());
        Assert.All(host.Claims.Limits.Skip(1), count => Assert.Equal(1, count));
        if (held is not null) Assert.True(await host.Outbox.ReleaseAsync(held.OutboxRecordId, held.DispatchAttempt, host.Token));
    }

    [Fact]
    public async Task PendingGroupedReadAndHostedWorkerShareBothReservationPools()
    {
        await using var host = new ContinuationHost(3, grouping: new(3, 3, 2, 3), advertise: true);
        await SeedAsync(host, 1, 2);
        var gate = host.Claims.Gate = new();
        var once = host.Pump.PumpOnceAsync(host.Request(), host.Token);
        await host.Claims.Acquired.Task.WaitAsync(host.Token);
        Assert.Equal(0, host.Pump.AvailableWorkers);
        Assert.Equal(0, host.Pump.AvailableExtras);
        Assert.Equal(0, await host.Pump.PumpOnceAsync(host.Request(), host.Token));
        Assert.Single(host.Claims.Requests);
        host.Claims.Gate = null;
        gate.ReturnClaim.SetResult();
        Assert.Equal(1, await host.Step.NextAsync(host.Token));
        Assert.Equal(2, host.Pump.AvailableWorkers);
        Assert.Equal(0, host.Pump.AvailableExtras);
        await SeedAsync(host, 2, 2);
        await host.StartAsync();
        Assert.Equal(2, await host.Step.NextAsync(host.Token));
        Assert.Equal(new ContinuationClaimBudget(2, 0, 3), host.Claims.Requests.Last().Grouping);
        Assert.Equal(4, host.Claims.Active.Count);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        host.Step.Release(1);
        Assert.Equal(3, await once.WaitAsync(host.Token));
        Assert.Equal(2, host.Pump.AvailableExtras);
    }

    [Theory]
    [InlineData("attempt")]
    [InlineData("oversized")]
    [InlineData("heads")]
    [InlineData("untagged")]
    [InlineData("missing-stream")]
    [InlineData("wrong-stream")]
    [InlineData("kind")]
    public async Task EntireInvalidReplyIsRejectedBeforeDispatchAndKnownAttemptsAreReleased(string invalid)
    {
        await using var host = new ContinuationHost(1, grouping: new(1, 3, 2, 3), advertise: true);
        await host.AdmitAsync(1);
        var other = Guid.NewGuid();
        host.Step.Release(1);
        host.Claims.Reply = rows =>
        {
            Assert.Equal(2, rows.Count);
            var first = rows[0];
            var second = rows[1];
            return invalid switch
            {
                "attempt" => [first, second, second with { DispatchAttempt = second.DispatchAttempt + 1 }],
                "oversized" => [first, second, first with { OutboxRecordId = OutboxRecordId.New() },
                    second with { OutboxRecordId = OutboxRecordId.New() }],
                "heads" => [first, second with { WorkerInstanceId = other, ClaimedStreamId = other }],
                "untagged" => [first, second with { WorkerInstanceId = null }],
                "missing-stream" => [first, second with { ClaimedStreamId = null }],
                "wrong-stream" => [first, second with { ClaimedStreamId = other }],
                _ => [first, second with { Kind = OutboxKinds.WorkflowEvent }]
            };
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => host.Pump.PumpOnceAsync(host.Request(), host.Token));
        Assert.Empty(host.Step.Entries);
        Assert.Empty(host.Claims.Active);
        Assert.Single(host.Claims.Requests);
        Assert.Equal(2, host.Claims.Deliveries.Count);
        Assert.All(host.Claims.Deliveries, row =>
            Assert.Contains((row.OutboxRecordId, row.DispatchAttempt), host.Claims.Releases));
        if (invalid == "attempt") Assert.Contains((host.Claims.Deliveries.Last().OutboxRecordId, 2), host.Claims.Releases);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.Equal(2, host.Pump.AvailableExtras);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 1)]
    public async Task ThreeRowsWithinReadLimitStillCannotExceedPerKeyOrExtraLimit(int perKey, int extras)
    {
        await using var host = new ContinuationHost(2, grouping: new(2, perKey, extras, 3), advertise: true);
        await SeedAsync(host, 1, 2);
        host.Step.Release(1);
        host.Claims.Select = request => request with { Grouping = new(1, 2, 3) };
        await Assert.ThrowsAsync<InvalidDataException>(() => host.Pump.PumpOnceAsync(host.Request(), host.Token));
        var request = Assert.Single(host.Claims.Requests);
        Assert.Equal(3, request.MaxCount);
        Assert.Equal(new ContinuationClaimBudget(2, extras, perKey), request.Grouping);
        Assert.Equal(3, host.Claims.Deliveries.Count);
        Assert.Equal(3, host.Claims.Releases.Count);
        Assert.Empty(host.Claims.Active);
        Assert.Empty(host.Step.Entries);
        Assert.Equal(2, host.Pump.AvailableWorkers);
        Assert.Equal(extras, host.Pump.AvailableExtras);
    }

    [Fact]
    [Trait("AC", "AC-685")]
    public async Task StopDuringGroupedReadRetainsBothPermitsUntilReleaseCompletes()
    {
        await using var host = new ContinuationHost(1, grouping: new(1, 3, 2, 3), advertise: true);
        await SeedAsync(host, 1, 2);
        var gate = host.Claims.Gate = new();
        using var stop = new CancellationTokenSource();
        var visit = host.Pump.PumpOnceAsync(host.Request(), host.Token, stop.Token);
        try
        {
            await host.Claims.Acquired.Task.WaitAsync(host.Token);
            stop.Cancel();
            gate.ReturnClaim.SetResult();
            await gate.Releasing.Task.WaitAsync(host.Token);
            Assert.Equal(0, host.Pump.AvailableWorkers);
            Assert.Equal(0, host.Pump.AvailableExtras);
            Assert.Equal(0, await host.Pump.PumpOnceAsync(host.Request(), host.Token));
            Assert.Single(host.Claims.Requests);
        }
        finally
        {
            gate.ReturnClaim.TrySetResult();
            gate.AllowRelease.TrySetResult();
        }
        Assert.Equal(0, await visit.WaitAsync(host.Token));
        Assert.Empty(host.Step.Entries);
        Assert.Empty(host.Claims.Active);
        Assert.Equal(3, host.Claims.Releases.Count);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.Equal(2, host.Pump.AvailableExtras);
    }

    [Fact]
    [Trait("AC", "AC-685")]
    public async Task LostReplyDoesNotIssueFallbackAndAReplacementReclaimsAfterExpiry()
    {
        await using var host = new ContinuationHost(1, grouping: new(1, 3, 2, 3), advertise: true);
        await SeedAsync(host, 1, 2);
        host.Claims.Reply = _ => throw new IOException("Lost reply.");
        await Assert.ThrowsAsync<IOException>(() => host.Pump.PumpOnceAsync(host.Request(), host.Token));
        Assert.NotNull(Assert.Single(host.Claims.Requests).Grouping);
        Assert.Empty(host.Step.Entries);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.Equal(2, host.Pump.AvailableExtras);
        Assert.Empty(await host.Outbox.ClaimAsync(host.Request(), host.Token));
        host.Clock.Inner.Advance(TimeSpan.FromMinutes(5));
        // A fresh never-claimed sibling may precede an expired attempt in turn
        // order. Allow the replacement to read the entire stream in one group.
        var replacement = host.Request() with { Grouping = new(1, 99, 100) };
        var reclaimed = await host.Outbox.ClaimAsync(replacement, host.Token);
        Assert.Equal(3, host.Claims.Deliveries.Count);
        foreach (var old in host.Claims.Deliveries)
        {
            var current = Assert.Single(reclaimed, row => row.OutboxRecordId == old.OutboxRecordId);
            Assert.Equal(old.DispatchAttempt + 1, current.DispatchAttempt);
            Assert.False(await host.Outbox.ReleaseAsync(old.OutboxRecordId, old.DispatchAttempt, host.Token));
        }
        foreach (var current in reclaimed)
            Assert.True(await host.Outbox.ReleaseAsync(current.OutboxRecordId, current.DispatchAttempt, host.Token));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("missing-guid")]
    [Trait("AC", "AC-685")]
    public async Task MalformedAndFutureSiblingsAreSettledIndividuallyWithoutConsumingExtraPermits(string? invalid)
    {
        await using var host = new ContinuationHost(1, grouping: new(1, 3, 2, 3), advertise: true);
        await SeedAsync(host, 1, 2);
        host.Claims.Reply = rows =>
        {
            var deferred = DurableContinuationSignal.Deserialize(rows[2].Payload) with
                { NotBefore = host.Clock.GetUtcNow().AddMinutes(1) };
            var json = System.Text.Encoding.UTF8.GetString(rows[0].Payload);
            byte[] malformed = invalid is null ? [1] : System.Text.Encoding.UTF8.GetBytes(
                json.Replace(deferred.InstanceId.Value.ToString(), invalid, StringComparison.OrdinalIgnoreCase));
            return [rows[0] with { Payload = malformed }, rows[1], rows[2] with { Payload = deferred.Serialize() }];
        };
        var visit = host.Pump.PumpOnceAsync(host.Request(), host.Token);
        Assert.Equal(1, await host.Step.NextAsync(host.Token));
        Assert.Equal(2, host.Pump.AvailableExtras);
        Assert.Single(host.Claims.Active);
        host.Step.Release(1);
        Assert.Equal(1, await visit.WaitAsync(host.Token));
        Assert.Equal([1], host.Step.Entries);
        await AssertStatesAsync(host, OutboxRecordState.Poisoned, OutboxRecordState.Dispatched, OutboxRecordState.Retryable);
    }

    [Fact]
    [Trait("AC", "AC-685")]
    public async Task PartialMarkAndFailedCleanupLeaveSettledAndRecoverableSiblings()
    {
        await using var host = new ContinuationHost(1, grouping: new(1, 3, 2, 3), advertise: true);
        await SeedAsync(host, 1, 2);
        var visit = host.Pump.PumpOnceAsync(host.Request(), host.Token);
        Assert.Equal(1, await host.Step.NextAsync(host.Token));
        var second = host.Claims.Deliveries.ElementAt(1);
        host.Claims.FailMark = host.Claims.FailRelease = second.OutboxRecordId;
        host.Step.Release(1);
        var error = await Assert.ThrowsAsync<AggregateException>(() => visit.WaitAsync(host.Token));
        Assert.Contains(error.Flatten().InnerExceptions, e => e.Message == "Mark interrupted.");
        Assert.Contains(error.Flatten().InnerExceptions, e => e.Message == "Release interrupted.");
        await AssertStatesAsync(host, OutboxRecordState.Dispatched, OutboxRecordState.Claimed, OutboxRecordState.Retryable);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.Equal(2, host.Pump.AvailableExtras);
        Assert.Equal(second.OutboxRecordId, Assert.Single(host.Claims.Active).Key);
        Assert.Empty(await host.Outbox.ClaimAsync(host.Request(), host.Token));
    }

    private static async Task AssertStatesAsync(ContinuationHost host, params OutboxRecordState[] expected)
    {
        var actual = new List<OutboxRecordState>();
        foreach (var row in host.Claims.Deliveries)
            actual.Add((await host.Outbox.GetStateAsync(row.OutboxRecordId, host.Token)).Value);
        Assert.Equal(expected, actual);
    }

    private static async Task<int[]> NextAsync(ContinuationHost host, int count)
    {
        var entered = new int[count];
        for (var i = 0; i < count; i++) entered[i] = await host.Step.NextAsync(host.Token);
        return entered;
    }

    // Seed independent delivery IDs for one committed position under a real
    // grant. The worker still has to acquire execution authority separately.
    private static async Task SeedAsync(ContinuationHost host, int value, int extras)
    {
        var id = await host.AdmitAsync(value);
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(host.Store);
        var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(id.Value,
            (row, now) => row.Take(Guid.NewGuid(), "drain", now, InstanceControl.None), host.Token));
        var events = await host.Store.LoadTailAsync(new(id), StreamVersion.Empty, host.Token);
        var signal = new DurableContinuationSignal { InstanceId = id, OccurredAt = host.Clock.GetUtcNow() };
        Assert.True((await host.Store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = new(events.Count), Owner = grant,
            OutboxRecords = Enumerable.Range(0, extras).Select(_ =>
                new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, signal.Serialize())
                    { WorkerInstanceId = id.Value }).ToArray()
        }, host.Token)).IsSuccess);
        Assert.True(await authority.UpdateAuthorityAsync(id.Value,
            (row, now) => row.Release(grant, now, retry: false), host.Token));
    }
}
