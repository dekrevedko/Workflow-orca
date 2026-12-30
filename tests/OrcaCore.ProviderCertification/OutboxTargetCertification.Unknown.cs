using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public abstract partial class OutboxTargetCertification
{
    public static TheoryData<string, string, int> UnknownClaims()
    {
        var cases = new TheoryData<string, string, int>();
        foreach (var shape in new[] { "custom", "continuation", "dag-ready", "dag-start", "untyped", "waiting", "entered" })
            foreach (var claim in new[] { "live", "expired", "cleared" })
                foreach (var state in new[] { 5, -1 })
                    // An entered publication cannot be released, so it never has a cleared claim with this attempt.
                    if ((shape, claim) != ("entered", "cleared")) cases.Add(shape, claim, state);
        return cases;
    }

    // The row was claimed first, so only its state can refuse the handle that owns this attempt.
    [Theory]
    [MemberData(nameof(UnknownClaims))]
    public Task UnknownStateIsInertForItsOwnAttempt(string shape, string claim, int state) =>
        AssertInertAsync(shape, claim, id => store.PlantAsync(id, state, Token), state);

    protected async Task AssertInertAsync(string shape, string claim, Func<Guid, Task> plant, int reported)
    {
        var row = await ClaimedAsync(shape);
        if (claim == "cleared") Assert.True(await ReleaseAsync(row));
        await plant(row.OutboxRecordId.Value);
        var before = await store.EvidenceAsync(Token);
        try
        {
            var now = DateTimeOffset.UtcNow + (claim == "expired" ? 2 * Lease : TimeSpan.Zero);
            Clock.TestUtcNow = () => now;
            foreach (var target in new[] { 0, 1, 2, 3, 4, 5, 999, -1 }) Assert.False(await MarkAsync(row, target));
            Assert.False(await Outbox.MarkPoisonedAsync(row.OutboxRecordId, row.DispatchAttempt, "legacy", "legacy", Token));
            Assert.False(await ReleaseAsync(row));
            Assert.False(await EnterAsync(row));
            Assert.Equal(before, await store.EvidenceAsync(Token));
            var raw = await store.RawAsync(row.OutboxRecordId.Value, Token);
            Assert.Null(await NextAsync(row));
            Assert.Equal(raw, await store.RawAsync(row.OutboxRecordId.Value, Token));
        }
        finally { Clock.TestUtcNow = null; }
        Assert.Equal(reported, (int)(await Outbox.GetStateAsync(row.OutboxRecordId, Token)).Value);
        Assert.Equal(reported, (int)(await Outbox.GetDispatchSnapshotAsync(row.OutboxRecordId, Token)).Value.State);
        Assert.Empty(await EpisodesAsync(row));
        await store.PlantAsync(row.OutboxRecordId.Value, 1, Token);
    }

    private async Task<(OutboxWrite Row, DeadLetter Failure)> FailedAsync()
    {
        var row = await ClaimedAsync("entered", limit: 1);
        Assert.True(await MarkAsync(row, 3));
        return (row, Assert.Single(await EpisodesAsync(row)));
    }

    private async Task<DeadLetterOutcome> RedriveAsync(DeadLetter failed) => (await DeadLetters.RedriveAsync(new(Guid.NewGuid(),
        failed.Store, failed.Id, failed.DeliveryId, failed.Generation, failed.Revision, "Reconciled with the ledger"), Token)).Outcome;

    [Fact]
    public Task UnknownStateIsNeverRedriven() => AssertNotRedrivenAsync(id => store.PlantAsync(id, 999, Token));

    protected async Task AssertNotRedrivenAsync(Func<Guid, Task> plant)
    {
        var (row, failed) = await FailedAsync();
        await plant(row.OutboxRecordId.Value);
        var raw = await store.RawAsync(row.OutboxRecordId.Value, Token);
        Assert.Equal(DeadLetterOutcome.Conflict, await RedriveAsync(failed));
        Assert.Equal(raw, await store.RawAsync(row.OutboxRecordId.Value, Token));
        Assert.Equal(DeadLetterStatus.Open, Assert.Single(await EpisodesAsync(row)).Status);
        Assert.Null(await NextAsync(row));
        await store.PlantAsync(row.OutboxRecordId.Value, 1, Token);
    }

    [Fact]
    public async Task InventoryReportsTheStoredAttemptAndGeneration()
    {
        var (first, failed) = await FailedAsync();
        Assert.Equal(DeadLetterOutcome.Redriven, await RedriveAsync(failed));
        var row = Assert.IsType<OutboxWrite>(await NextAsync(first));
        await store.PlantAsync(row.OutboxRecordId.Value, 999, Token);
        var key = row.OutboxRecordId.Value.ToString("D");
        Assert.Equal(new OutboxFinding(key, row.Kind, 2, "999", 1, "unknown-state"),
            Assert.Single(await store.InventoryAsync(Token), f => f.RecordKey == key));
        await store.PlantAsync(row.OutboxRecordId.Value, 1, Token);
    }
}
