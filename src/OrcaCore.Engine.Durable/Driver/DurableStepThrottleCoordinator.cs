using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Threading.Channels;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Abstractions.Diagnostics;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed class DurableStepThrottleCoordinator
{
    private readonly ConcurrentDictionary<Type, ThrottleState> throttles;
    private readonly ObservableGauge<long>[] gauges;

    internal DurableStepThrottleCoordinator(IReadOnlyDictionary<Type, int>? configured = null)
    {
        throttles = new ConcurrentDictionary<Type, ThrottleState>(
            (configured ?? new Dictionary<Type, int>()).Select(pair =>
            {
                if (pair.Value <= 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(configured),
                        pair.Value,
                        "Step throttle limits must be positive.");
                }

                return new KeyValuePair<Type, ThrottleState>(
                    pair.Key,
                    new ThrottleState(pair.Key, pair.Value));
            }));
        gauges =
        [
            OrcaCoreDurableDiagnostics.Meter.CreateObservableGauge<long>(
                OrcaCoreMetrics.GovernanceConfiguredLimit,
                () => Observe(snapshot => snapshot.ConfiguredLimit)),
            OrcaCoreDurableDiagnostics.Meter.CreateObservableGauge<long>(
                OrcaCoreMetrics.GovernanceActiveSlots,
                () => Observe(snapshot => snapshot.ActiveSlots)),
            OrcaCoreDurableDiagnostics.Meter.CreateObservableGauge<long>(
                OrcaCoreMetrics.GovernanceWaitDepth,
                () => Observe(snapshot => snapshot.WaitDepth)),
            OrcaCoreDurableDiagnostics.Meter.CreateObservableGauge<long>(
                OrcaCoreMetrics.GovernanceCancellations,
                () => Observe(snapshot => snapshot.Cancellations))
        ];
    }

    internal bool IsConfigured(Type? exactStepType) =>
        exactStepType is not null && throttles.ContainsKey(exactStepType);

    internal bool TryEnter(Type? exactStepType, out DurableStepThrottleLease lease)
    {
        if (exactStepType is null || !throttles.TryGetValue(exactStepType, out var throttle))
        {
            lease = DurableStepThrottleLease.Empty;
            return true;
        }

        if (!throttle.Tokens.Reader.TryRead(out _))
        {
            lease = DurableStepThrottleLease.Empty;
            return false;
        }

        throttle.RecordGrant();
        lease = new DurableStepThrottleLease(throttle);
        return true;
    }

    internal async ValueTask<DurableStepThrottleLease> EnterAsync(
        Type exactStepType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exactStepType);
        if (!throttles.TryGetValue(exactStepType, out var throttle))
        {
            return DurableStepThrottleLease.Empty;
        }

        throttle.RecordWait();
        try
        {
            _ = await throttle.Tokens.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throttle.RecordCancellation();
            throw;
        }
        finally
        {
            throttle.EndWait();
        }

        throttle.RecordGrant();
        return new DurableStepThrottleLease(throttle);
    }

    internal async ValueTask<DurableStepThrottleLease?> EnterBeforeDeadlineAsync(
        Type stepType, DateTimeOffset deadline, TimeProvider timeProvider, CancellationToken cancellationToken,
        Func<ValueTask<DateTimeOffset>>? readClock = null)
    {
        ValueTask<DateTimeOffset> NowAsync() => readClock?.Invoke() ?? ValueTask.FromResult(timeProvider.GetUtcNow());
        if (deadline <= await NowAsync().ConfigureAwait(false)) return null;
        using var waitStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var entering = EnterAsync(stepType, waitStop.Token).AsTask();
        var transferred = false;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = deadline - await NowAsync().ConfigureAwait(false);
                if (remaining <= TimeSpan.Zero) return null;
                if (entering.IsCompleted)
                {
                    var lease = await entering.ConfigureAwait(false);
                    if (deadline <= await NowAsync().ConfigureAwait(false)) return null;
                    transferred = true; return lease;
                }
                using var tickStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var interval = remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1)
                    : TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(remaining.TotalMilliseconds)));
                try { await Task.WhenAny(entering, Task.Delay(interval, timeProvider, tickStop.Token)).ConfigureAwait(false); }
                finally { await tickStop.CancelAsync().ConfigureAwait(false); }
                // A wall-clock regression re-arms the original absolute deadline.
            }
        }
        finally
        {
            if (!transferred)
            {
                await waitStop.CancelAsync().ConfigureAwait(false);
                try { await (await entering.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
                catch (OperationCanceledException) when (waitStop.IsCancellationRequested) { }
            }
        }
    }

    internal IReadOnlyList<StepThrottleDebugSnapshot> Snapshot() =>
        throttles.Values
            .OrderBy(throttle => throttle.StepType.FullName, StringComparer.Ordinal)
            .Select(throttle => throttle.Snapshot())
            .ToArray();

    private IEnumerable<Measurement<long>> Observe(
        Func<StepThrottleDebugSnapshot, long> selector) =>
        Snapshot().Select(snapshot => new Measurement<long>(
            selector(snapshot),
            new KeyValuePair<string, object?>("governance.kind", "step-type"),
            new KeyValuePair<string, object?>(
                "governance.name",
                snapshot.StepType.AssemblyQualifiedName ??
                snapshot.StepType.FullName ??
                snapshot.StepType.Name),
            new KeyValuePair<string, object?>("workflow.mode", "durable")));

    internal sealed class ThrottleState
    {
        private long active;
        private long cancellations;
        private long waitDepth;

        internal ThrottleState(Type stepType, int capacity)
        {
            StepType = stepType;
            Capacity = capacity;
            Tokens = Channel.CreateBounded<byte>(new BoundedChannelOptions(capacity)
            {
                AllowSynchronousContinuations = true,
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false
            });
            for (var index = 0; index < capacity; index++)
            {
                if (!Tokens.Writer.TryWrite(0))
                {
                    throw new InvalidOperationException("Could not initialize a durable step throttle.");
                }
            }
        }

        internal Type StepType { get; }

        internal int Capacity { get; }

        internal Channel<byte> Tokens { get; }

        internal void RecordGrant() => Interlocked.Increment(ref active);

        internal void RecordWait() => Interlocked.Increment(ref waitDepth);

        internal void EndWait() => Interlocked.Decrement(ref waitDepth);

        internal void RecordCancellation() => Interlocked.Increment(ref cancellations);

        internal void Release()
        {
            if (!Tokens.Writer.TryWrite(0))
            {
                throw new InvalidOperationException("A durable step-throttle token could not be returned.");
            }

            Interlocked.Decrement(ref active);
        }

        internal StepThrottleDebugSnapshot Snapshot() =>
            new(
                StepType,
                Capacity,
                checked((int)Volatile.Read(ref active)),
                checked((int)Volatile.Read(ref waitDepth)),
                Volatile.Read(ref cancellations));
    }
}

internal sealed class DurableStepThrottleLease : IAsyncDisposable
{
    internal static DurableStepThrottleLease Empty { get; } = new(null);

    private readonly DurableStepThrottleCoordinator.ThrottleState? throttle;
    private int released;
    private int transferred;

    internal DurableStepThrottleLease(DurableStepThrottleCoordinator.ThrottleState? throttle)
    {
        this.throttle = throttle;
    }

    public ValueTask DisposeAsync()
    {
        if (throttle is not null && Volatile.Read(ref transferred) == 0)
        {
            Release();
        }

        return ValueTask.CompletedTask;
    }

    internal Task RetainUntil(Task physicalAttempt)
    {
        ArgumentNullException.ThrowIfNull(physicalAttempt);
        // Empty is shared by every unthrottled invocation. It owns no slot to transfer.
        if (throttle is null) return physicalAttempt;
        if (Interlocked.CompareExchange(ref transferred, 1, 0) != 0)
        {
            throw new InvalidOperationException("Step-throttle lease ownership was already transferred.");
        }

        return ReleaseAfterAsync(physicalAttempt);
    }

    private async Task ReleaseAfterAsync(Task physicalAttempt)
    {
        try
        {
            await physicalAttempt.ConfigureAwait(false);
        }
        catch
        {
            // Logical execution owns the result. Physical completion owns only slot release.
        }

        Release();
    }

    private void Release()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
        {
            throttle?.Release();
        }
    }
}

internal sealed record StepThrottleDebugSnapshot(
    Type StepType,
    int ConfiguredLimit,
    int ActiveSlots,
    int WaitDepth,
    long Cancellations);
