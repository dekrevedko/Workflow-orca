using AwesomeAssertions;
using OrcaCore.Engine.Durable.Driver;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class DurableDeadlineWinnerRaceTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task SelectedTimeout_RemainsWinnerWhenPostSelectionWorkCompletesExecution()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30)); var token = deadline.Token;
        var clock = new Clock(); var due = clock.Now;
        var execution = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var publish = new ManualResetEventSlim(); var timeoutCalls = 0;
        var selector = new DurablePolicyWinnerSelector(clock, due, () =>
        {
            Interlocked.Increment(ref timeoutCalls); execution.TrySetResult(); entered.TrySetResult(); publish.Wait(token);
        }, _ => false);
        var callback = Task.Run(() => selector.OnTimer(), token);
        try
        {
            await entered.Task.WaitAsync(token);
            clock.Now = due.AddTicks(-1);
            // The actual timeout is already elected, but its notification is still held.
            // A completed wrapper and a clock rollback cannot grant a second election.
            var selection = selector.WaitForResultAsync(execution.Task);
            selection.IsCompleted.Should().BeFalse("[D04.single-winner] elected timeout cannot be replaced before notification publication"); publish.Set();
            (await selection).Should().BeFalse("[D04.single-winner] selected timeout survives a completed wrapper before publication");
            timeoutCalls.Should().Be(1);
        }
        finally { publish.Set(); await callback; }
    }

    [Fact]
    public async Task TimeoutWinnerSelector_SelectsOnceAndDoesNotReobserveTaskCompletion()
    {
        var clock = new Clock(); var due = clock.Now.AddTicks(1); var timeoutCalls = 0;
        var selector = new DurablePolicyWinnerSelector(clock, due, () => timeoutCalls++, _ => false);
        (await selector.ObserveAsync(() => ValueTask.FromResult(17), CancellationToken.None)).Should().Be(17);
        clock.Now = due;
        selector.OnTimer().Should().BeNull();
        selector.ObserveException(new IOException("capture failure after timely business return"));
        var capture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (await selector.WaitForResultAsync(capture.Task)).Should().BeTrue(
            "[D04.single-winner] a later callback or capture fault cannot replace the elected business result");
        capture.Task.IsCompleted.Should().BeFalse(); timeoutCalls.Should().Be(0); capture.SetResult();
    }
}
