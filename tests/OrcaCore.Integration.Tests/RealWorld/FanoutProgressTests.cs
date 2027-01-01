using Microsoft.Extensions.Time.Testing;

namespace OrcaCore.Integration.Tests.RealWorld;

public sealed class FanoutProgressTests
{
    [Fact]
    public async Task SlowJoinCanCrossTheOriginalDeadlineWhileEachMilestoneAdvances()
    {
        var clock = new FakeTimeProvider();
        var expected = new FanoutProgress(12, 12, Merged: true, Terminal: true);
        var samples = new Queue<FanoutProgress>([
            new(12, 11, false, false),
            new(12, 12, false, false),
            new(12, 12, true, false),
            expected
        ]);

        var final = await FanoutProgress.WaitAsync(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            return Task.FromResult(samples.Dequeue());
        }, clock, TestContext.Current.CancellationToken);

        Assert.Equal(expected, final);
        Assert.Empty(samples);
    }

    [Fact]
    public async Task RepeatedObservationsOfTheSameCompletedBranchesCannotHideAStalledJoin()
    {
        var clock = new FakeTimeProvider();
        var stalled = new FanoutProgress(12, 12, Merged: false, Terminal: false);
        var reads = 0;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => FanoutProgress.WaitAsync(_ =>
        {
            Assert.InRange(++reads, 1, 3);
            clock.Advance(TimeSpan.FromSeconds(11));
            return Task.FromResult(stalled);
        }, clock, TestContext.Current.CancellationToken));

        Assert.Equal(3, reads);
        Assert.Contains(stalled.ToString(), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OngoingReceiptsCannotExtendTheOverallDeadline()
    {
        var clock = new FakeTimeProvider();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(120), clock);
        var receipts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FanoutProgress.WaitAsync(_ =>
        {
            clock.Advance(TimeSpan.FromSeconds(15));
            Assert.InRange(++receipts, 1, 8);
            return Task.FromResult(new FanoutProgress(receipts, 0, false, false));
        }, clock, budget.Token));

        Assert.Equal(8, receipts);
    }
}
