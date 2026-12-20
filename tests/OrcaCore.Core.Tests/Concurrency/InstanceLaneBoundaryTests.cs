using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Concurrency;
using Xunit;

namespace OrcaCore.Core.Tests.Concurrency;

public sealed class InstanceLaneBoundaryTests
{
    private static InstanceId Key() => InstanceId.Parse(Guid.CreateVersion7().ToString());
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CancellationTokenSource Watchdog()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(10));
        return source;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-652")]
    public async Task SameReaderWaitFailsBeforeItCanQueue(bool viaAnotherKey)
    {
        using var guard = Watchdog();
        var lane = new InstanceLane();
        var key = Key();
        var calls = 0;
        async Task Nested(CancellationToken token)
        {
            await Task.Yield();
            var nested = lane.RunAsync(key, _ => Task.FromResult(Interlocked.Increment(ref calls)), token, control: true);
            Assert.True(nested.IsFaulted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => nested);
        }

        await lane.RunAsync(key, token => viaAnotherKey ? lane.RunAsync(Key(), Nested, token) : Nested(token),
            guard.Token).WaitAsync(guard.Token);
        Assert.Equal(0, calls);
        Assert.Equal(1, await lane.RunAsync(key, _ => Task.FromResult(1), guard.Token));
    }

    [Fact]
    [Trait("AC", "AC-652")]
    public async Task ReaderLeavesTheSubmitterStackAndRestoresEachCallersOwnContext()
    {
        using var guard = Watchdog();
        var firstValue = new object();
        var secondValue = new object();
        var ambient = new AsyncLocal<object?> { Value = firstValue };
        var caller = Thread.CurrentThread;
        var submitting = true;
        var lane = new InstanceLane();
        var key = Key();
        var entered = Signal();
        var release = Signal();
        var first = lane.RunAsync(key, async token =>
        {
            var inline = Thread.CurrentThread == caller && submitting;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return (Inline: inline, Ambient: ambient.Value);
        }, guard.Token);
        submitting = false;
        await entered.Task.WaitAsync(guard.Token);
        ambient.Value = secondValue;
        var second = lane.RunAsync(key, _ => Task.FromResult(ambient.Value), guard.Token);
        release.TrySetResult();
        var observed = await first.WaitAsync(guard.Token);
        Assert.False(observed.Inline);
        Assert.Same(firstValue, observed.Ambient);
        Assert.Same(secondValue, await second.WaitAsync(guard.Token));
        Assert.Same(secondValue, ambient.Value);
    }

    [Fact]
    [Trait("AC", "AC-652")]
    public async Task LateCallbackWithRetiredReaderContextCanSignalItsSuccessor()
    {
        using var guard = Watchdog();
        var retired = Signal();
        var key = Key();
        var lane = new InstanceLane(onLaneEvicted: _ => retired.TrySetResult());
        var successor = await lane.RunAsync(key, token =>
        {
            // Capture this reader's context and submit only after its turn retires.
            var late = Task.Run(async () =>
            {
                await retired.Task.WaitAsync(token);
                return await lane.RunAsync(key, _ => Task.FromResult(42), token, control: true);
            }, token);
            return Task.FromResult(late);
        }, guard.Token).WaitAsync(guard.Token);

        Assert.Equal(42, await successor.WaitAsync(guard.Token));
    }

    [Fact]
    [Trait("AC", "AC-652")]
    public async Task CancellationBetweenPublicationAndFirstPermitRetiresTheIdleLane()
    {
        using var guard = Watchdog();
        using var admission = new CancellationTokenSource();
        var retired = Signal();
        var calls = 0;
        var lane = new InstanceLane(onLaneSelected: key => _ = admission.CancelAsync(),
            onLaneEvicted: _ => retired.TrySetResult());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lane.RunAsync(Key(), _ => Task.FromResult(Interlocked.Increment(ref calls)), admission.Token));
        await retired.Task.WaitAsync(guard.Token);
        Assert.Equal(0, lane.ActiveLaneCount);
        Assert.Equal(0, calls);
    }

    [Fact]
    [Trait("AC", "AC-652")]
    public async Task OldReferenceRetriesAgainstSuccessorWithoutLosingOrDuplicatingWork()
    {
        using var guard = Watchdog();
        var token = guard.Token;
        var key = Key();
        var selected = Signal();
        var retired = Signal();
        var accepted = Signal();
        var firstRelease = Signal();
        var successorEntered = Signal();
        var successorRelease = Signal();
        using var resume = new ManualResetEventSlim();
        int selections = 0, admissions = 0, completed = 0;
        var lane = new InstanceLane(
            onWorkItemEnqueued: _ => { if (Interlocked.Increment(ref admissions) == 3) accepted.TrySetResult(); },
            onLaneEvicted: _ => retired.TrySetResult(),
            onLaneSelected: _ =>
            {
                if (Interlocked.Increment(ref selections) != 2) return;
                selected.TrySetResult();
                resume.Wait(token);
            });
        var first = lane.RunAsync(key, ct => firstRelease.Task.WaitAsync(ct), token);
        var stale = Task.Run(() => lane.RunAsync(key,
            _ => Task.FromResult(Interlocked.Increment(ref completed)), token), token);
        try
        {
            await selected.Task.WaitAsync(token);
            firstRelease.TrySetResult();
            await first.WaitAsync(token);
            await retired.Task.WaitAsync(token);
            var successor = lane.RunAsync(key, ct =>
            {
                successorEntered.TrySetResult();
                return successorRelease.Task.WaitAsync(ct);
            }, token);
            await successorEntered.Task.WaitAsync(token);
            resume.Set();
            await accepted.Task.WaitAsync(token);
            Assert.False(stale.IsCompleted);
            Assert.Equal(1, lane.ActiveLaneCount);
            successorRelease.TrySetResult();
            await successor.WaitAsync(token);
            Assert.Equal(1, await stale.WaitAsync(token));
            Assert.Equal(3, admissions);
            Assert.Equal(4, selections);
        }
        finally
        {
            firstRelease.TrySetResult();
            successorRelease.TrySetResult();
            resume.Set();
        }
    }

    [Fact]
    [Trait("AC", "AC-652")]
    public async Task FullOrdinaryMailboxReservesControlsAndBoundsConsecutiveControlTurns()
    {
        using var guard = Watchdog();
        using var excess = new CancellationTokenSource();
        var token = guard.Token;
        var hot = Key();
        var entered = Signal();
        var release = Signal();
        int accepted = 0;
        var lane = new InstanceLane(id => { if (id == hot) Interlocked.Increment(ref accepted); });
        var order = new List<int>();
        var holder = lane.RunAsync(hot, ct =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        }, token);
        Task<int> Submit(int number, CancellationToken ct) =>
            lane.RunAsync(hot, _ => { order.Add(number); return Task.FromResult(number); }, ct, control: number < 0);
        try
        {
            await entered.Task.WaitAsync(token);
            var ordinary = Enumerable.Range(1, 1024).Select(i => Submit(i, token)).ToArray();
            var full = Submit(1025, excess.Token);
            Assert.Equal(1 + ordinary.Length, accepted);
            var controls = Enumerable.Range(1, 64).Select(i => Submit(-i, token)).ToArray();
            var reservedFull = Submit(-65, excess.Token);
            Assert.Equal(1 + ordinary.Length + controls.Length, accepted);
            await excess.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => full.WaitAsync(token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reservedFull.WaitAsync(token));
            Assert.Equal(7, await lane.RunAsync(Key(), _ => Task.FromResult(7), token).WaitAsync(token));
            Assert.Empty(order);
            release.TrySetResult();
            await holder.WaitAsync(token);
            await Task.WhenAll(ordinary.Concat(controls)).WaitAsync(token);
            var expected = Enumerable.Range(0, 8)
                .SelectMany(burst => Enumerable.Range(1 + 8 * burst, 8).Select(n => -n).Append(burst + 1))
                .Concat(Enumerable.Range(9, 1024 - 8));
            Assert.Equal(expected, order);
        }
        finally { release.TrySetResult(); }
    }
}
