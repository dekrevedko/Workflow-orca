using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Shutdown;

public sealed class StableQuiescenceTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ObserverTimerCleanup_RemainsOwnedAcrossEitherTakePath(bool detached, bool throwing)
    {
        using var clock = new CleanupClock(throwing);
        var stopEntered = Signal();
        var releaseWorker = Signal();
        var stopCalls = 0;
        using var host = new EphemeralHostLifetime(clock, new object(), () =>
        {
            Interlocked.Increment(ref stopCalls);
            stopEntered.TrySetResult();
            return releaseWorker.Task;
        });
        using var cancelled = new CancellationTokenSource();
        var finite = host.StopAsync(TimeSpan.FromMinutes(1), cancelled.Token).AsTask();
        var live = host.StopAsync(Timeout.InfiniteTimeSpan, Token).AsTask();
        try
        {
            await stopEntered.Task.WaitAsync(Guard, Token);
            await clock.Created.Task.WaitAsync(Guard, Token);
            if (detached)
            {
                cancelled.Cancel();
                var result = Assert.IsType<EphemeralHostShutdownResult.Incomplete>(await finite.WaitAsync(Guard, Token));
                Assert.Equal(EphemeralHostShutdownIncompleteReason.ObservationCancelled, result.Reason);
            }
            else releaseWorker.TrySetResult();

            await clock.Disposing.Task.WaitAsync(Guard, Token);
            releaseWorker.TrySetResult();
            _ = await WaitForPending(host, 1);
            Assert.False(live.IsCompleted);
            if (!detached) Assert.False(finite.IsCompleted);
            Assert.Equal(1, clock.DisposeCalls);

            clock.AllowDispose.Set();
            await clock.DisposeExited.Task.WaitAsync(Guard, Token);
            var final = await live.WaitAsync(Guard, Token);
            if (throwing)
            {
                Assert.Equal(EphemeralHostShutdownIncompleteReason.ShutdownFaulted,
                    Assert.IsType<EphemeralHostShutdownResult.Incomplete>(final).Reason);
                var sticky = await WaitForPending(host, 1);
                Assert.Equal(EphemeralHostShutdownIncompleteReason.ShutdownFaulted, sticky.Reason);
            }
            else
            {
                Assert.IsType<EphemeralHostShutdownResult.Completed>(final);
                clock.RejectReads = true;
                Assert.Same(final, await host.StopAsync(TimeSpan.Zero, Token));
                Assert.Same(final, await host.StopAsync(TimeSpan.FromMinutes(1), Token));
            }
            if (!detached)
            {
                var first = await finite.WaitAsync(Guard, Token);
                if (throwing) Assert.Equal(EphemeralHostShutdownIncompleteReason.ShutdownFaulted,
                    Assert.IsType<EphemeralHostShutdownResult.Incomplete>(first).Reason);
                else Assert.Same(final, first);
            }
            Assert.Equal(1, stopCalls);
            Assert.Equal(1, clock.DisposeCalls);
        }
        finally
        {
            releaseWorker.TrySetResult();
            clock.AllowDispose.Set();
            await clock.DisposeExited.Task.WaitAsync(Guard, CancellationToken.None);
            await Task.WhenAll(finite, live).WaitAsync(Guard, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnteredRetentionSweep_OutlivesProducerSeal_AndOwnsItsFinalReturn(bool throwing)
    {
        using var clock = new SweepClock(throwing);
        var sealedProducer = Signal();
        var releaseWorker = Signal();
        EphemeralRetentionCoordinator? retention = null;
        using var host = new EphemeralHostLifetime(clock, new object(), () =>
        {
            retention!.Dispose();
            sealedProducer.TrySetResult();
            return releaseWorker.Task;
        });
        using var coordinator = retention = new EphemeralRetentionCoordinator(clock,
            new EphemeralTerminalRetentionSettings(2, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1)), host);
        var callback = Task.Run(clock.Timer!.Fire, CancellationToken.None);
        Task<EphemeralHostShutdownResult>? live = null;
        try
        {
            await clock.Entered.Task.WaitAsync(Guard, Token);
            live = host.StopAsync(Timeout.InfiniteTimeSpan, Token).AsTask();
            await sealedProducer.Task.WaitAsync(Guard, Token);
            var both = Assert.IsType<EphemeralHostShutdownResult.Incomplete>(await host.StopAsync(TimeSpan.Zero, Token));
            Assert.Equal(2, both.PendingWorkCount); // Held stop worker + already-entered sweep, before reporting ownership.
            releaseWorker.TrySetResult();
            _ = await WaitForPending(host, 1); // Actual worker lease has now returned; only the blocked sweep remains.
            Assert.False(live.IsCompleted);
            var reads = clock.Reads;
            var changes = clock.Timer.Changes;
            clock.Timer.Fire(); // A captured trampoline can still arrive after its timer is disposed.
            Assert.Equal(reads, clock.Reads);
            Assert.Equal(changes, clock.Timer.Changes);

            clock.AllowTimestamp.Set();
            await callback.WaitAsync(Guard, Token);
            var final = await live.WaitAsync(Guard, Token);
            if (throwing)
            {
                Assert.Equal(EphemeralHostShutdownIncompleteReason.ShutdownFaulted,
                    Assert.IsType<EphemeralHostShutdownResult.Incomplete>(final).Reason);
                var sticky = Assert.IsType<EphemeralHostShutdownResult.Incomplete>(await host.StopAsync(TimeSpan.Zero, Token));
                Assert.Equal(EphemeralHostShutdownIncompleteReason.ShutdownFaulted, sticky.Reason);
                Assert.Equal(1, sticky.PendingWorkCount);
            }
            else
            {
                Assert.IsType<EphemeralHostShutdownResult.Completed>(final);
                Assert.Same(final, await host.StopAsync(TimeSpan.Zero, Token));
            }
            reads = clock.Reads;
            clock.Timer.Fire();
            Assert.Equal(reads, clock.Reads);
            Assert.Equal(changes, clock.Timer.Changes);
        }
        finally
        {
            releaseWorker.TrySetResult();
            clock.AllowTimestamp.Set();
            await callback.WaitAsync(Guard, CancellationToken.None);
            if (live is not null) await live.WaitAsync(Guard, CancellationToken.None);
        }
    }

    private static async Task<EphemeralHostShutdownResult.Incomplete> WaitForPending(EphemeralHostLifetime host, long expected)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(Guard);
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var result = Assert.IsType<EphemeralHostShutdownResult.Incomplete>(await host.StopAsync(TimeSpan.Zero, deadline.Token));
            if (result.PendingWorkCount == expected) return result;
            Assert.True(result.PendingWorkCount > expected, "ownership count fell below the required live owner");
            await Task.Yield();
        }
    }

    private sealed class ManualTimer(Action callback, Action dispose) : ITimer
    {
        internal int Changes;
        internal void Fire() => callback();
        public bool Change(TimeSpan dueTime, TimeSpan period) { Interlocked.Increment(ref Changes); return true; }
        public void Dispose() => dispose();
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class CleanupClock(bool throwing) : TimeProvider, IDisposable
    {
        internal TaskCompletionSource Created { get; } = Signal();
        internal TaskCompletionSource Disposing { get; } = Signal();
        internal TaskCompletionSource DisposeExited { get; } = Signal();
        internal ManualResetEventSlim AllowDispose { get; } = new();
        internal int DisposeCalls;
        internal bool RejectReads;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp()
        {
            if (RejectReads) throw new InvalidOperationException("clock read after Completed");
            return 0;
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (RejectReads) throw new InvalidOperationException("timer created after Completed");
            var timer = new ManualTimer(() => callback(state), () =>
            {
                Interlocked.Increment(ref DisposeCalls);
                Disposing.TrySetResult();
                try
                {
                    if (!AllowDispose.Wait(Guard)) throw new TimeoutException("test timer cleanup was not released");
                    if (throwing) throw new InvalidOperationException("observer timer cleanup failed");
                }
                finally { DisposeExited.TrySetResult(); }
            });
            Created.TrySetResult();
            return timer;
        }
        public void Dispose() => AllowDispose.Dispose();
    }

    private sealed class SweepClock(bool throwing) : TimeProvider, IDisposable
    {
        internal TaskCompletionSource Entered { get; } = Signal();
        internal ManualResetEventSlim AllowTimestamp { get; } = new();
        internal ManualTimer? Timer;
        internal int Reads;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp()
        {
            if (Interlocked.Increment(ref Reads) == 1)
            {
                Entered.TrySetResult();
                if (!AllowTimestamp.Wait(Guard)) throw new TimeoutException("test sweep was not released");
                if (throwing) throw new InvalidOperationException("entered sweep dependency failed");
            }
            return 0;
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            Timer = new ManualTimer(() => callback(state), () => { });
        public void Dispose() => AllowTimestamp.Dispose();
    }
}
