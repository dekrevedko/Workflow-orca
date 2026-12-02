using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Durable.Hosting.Dag;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DagFacadeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitersShareOnePhysicalObserver(bool cancelLast)
    {
        using var deadline = Deadline(60);
        var token = deadline.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var peers = CancellationTokenSource.CreateLinkedTokenSource(token);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DagEventStoreProbe();
        var (host, run) = await StartGatedRunAsync(gate, "observer-admission", token, probe);
        probe.HoldNextSubscription(run.RunId.Value);
        try
        {
            var first = run.WaitForTerminalAsync(caller.Token).AsTask();
            await probe.Entered.Task.WaitAsync(token);
            var other = Enumerable.Range(0, 2047).Select(_ => run.WaitForTerminalAsync(peers.Token).AsTask()).ToArray();
            var operations = host.Services.GetRequiredService<IWorkflowOperationalStore>();
            async Task<long> CountAsync() => (await operations.GetOperatorStatisticsAsync(token)).Pressure.ActiveDagObserverCount;
            (await CountAsync()).Should().Be(1);
            await caller.CancelAsync();
            (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first)).CancellationToken.Should().Be(caller.Token);
            other.Should().OnlyContain(wait => !wait.IsCompleted);
            (await CountAsync()).Should().Be(1);
            if (cancelLast)
            {
                await peers.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(other));
                (await CountAsync()).Should().Be(0);
                var reattached = run.WaitForTerminalAsync(token).AsTask();
                await probe.NextSubscription.Task.WaitAsync(token);
                (await CountAsync()).Should().Be(1);
                gate.TrySetResult();
                (await reattached).Status.Should().Be(DagRunStatus.Succeeded);
            }
            else
            {
                probe.Release.TrySetResult();
                gate.TrySetResult();
                var completions = await Task.WhenAll(other).WaitAsync(token);
                completions.Should().OnlyContain(result => result.Status == DagRunStatus.Succeeded);
            }
            (await CountAsync()).Should().Be(0);
        }
        finally
        {
            probe.Release.TrySetResult();
            gate.TrySetResult();
            await StopAsync(host);
        }
    }
    [Fact]
    public async Task NewWaiterWaitsForLastCallerUnsubscribeToFinish()
    {
        using var deadline = Deadline(60);
        var token = deadline.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DagEventStoreProbe { HoldUnsubscribe = true };
        var (host, run) = await StartGatedRunAsync(gate, "observer-cleanup", token, probe);
        probe.HoldNextSubscription(run.RunId.Value);
        try
        {
            var notifications = host.Services.GetRequiredService<DurableDagNotifications>();
            var runs = host.Services.GetRequiredService<DurableDagRunStore>();
            var snapshot = (await runs.ReadAsync(run.RunId.Value, token))!;
            var first = notifications.WaitForChangeAsync(run.RunId.Value, snapshot.StreamVersion, caller.Token).AsTask();
            await probe.Entered.Task.WaitAsync(token);
            probe.Release.TrySetResult();
            await caller.CancelAsync();
            await probe.UnsubscribeEntered.Task.WaitAsync(token);
            var replacement = notifications.WaitForChangeAsync(run.RunId.Value, snapshot.StreamVersion, token).AsTask();
            probe.NextSubscription.Task.IsCompleted.Should().BeFalse();
            probe.ReleaseUnsubscribe.TrySetResult();
            await probe.NextSubscription.Task.WaitAsync(token);
            probe.SubscriptionDuringUnsubscribe.Should().BeFalse();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            gate.TrySetResult();
            (await replacement.WaitAsync(token)).StreamVersion.Value.Should().BeGreaterThan(snapshot.StreamVersion.Value);
        }
        finally
        {
            probe.Release.TrySetResult();
            probe.ReleaseUnsubscribe.TrySetResult();
            gate.TrySetResult();
            await StopAsync(host);
        }
    }
    [Fact]
    public async Task CapacityDenialForPendingRunSurfacesPublicException()
    {
        using var deadline = Deadline(60);
        var token = deadline.Token;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DagEventStoreProbe();
        var (host, run) = await StartGatedRunAsync(gate, "observer-capacity", token, probe);
        probe.OverrideSubscription = subscription => subscription.RunId == run.RunId.Value
            ? new DagRunSubscribeResultV1(DagRunSubscribeOutcomeV1.CapacityExceeded, subscription.AfterVersion)
            : null;
        try
        {
            var exception = await Assert.ThrowsAsync<DagObserverCapacityException>(
                () => run.WaitForTerminalAsync(token).AsTask());
            exception.RunId.Should().Be(run.RunId);
            exception.Limit.Should().Be(64);
            exception.Code.Should().Be("DAG-OBSERVER-CAPACITY");
        }
        finally
        {
            gate.TrySetResult();
            await StopAsync(host);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapacityDenialRechecksTerminalOrFaultedState(bool fault)
    {
        using var deadline = Deadline(60);
        var token = deadline.Token;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DagEventStoreProbe
        {
            AfterAppend = batch =>
            {
                if (batch.DagRun?.Records.Any(record => record.Kind == DagRunRecordKindV1.Terminal) == true)
                    terminalCommitted.TrySetResult();
            }
        };
        var (host, run) = await StartGatedRunAsync(gate, "observer-capacity-terminal", token, probe);
        probe.BeforeSubscription = async (subscription, cancellationToken) =>
        {
            if (subscription.RunId != run.RunId.Value) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        probe.OverrideSubscription = subscription => subscription.RunId == run.RunId.Value
            ? new DagRunSubscribeResultV1(DagRunSubscribeOutcomeV1.CapacityExceeded, subscription.AfterVersion)
            : null;
        try
        {
            var waiter = run.WaitForTerminalAsync(token).AsTask();
            await entered.Task.WaitAsync(token);
            if (fault)
                await FaultAsync(host, run.RunId.Value, token);
            else
            {
                gate.TrySetResult();
                await terminalCommitted.Task.WaitAsync(token);
            }
            release.TrySetResult();
            if (fault)
                await Assert.ThrowsAsync<DagRunFaultedException>(() => waiter.WaitAsync(token));
            else
                (await waiter.WaitAsync(token)).Status.Should().Be(DagRunStatus.Succeeded);
        }
        finally
        {
            release.TrySetResult();
            gate.TrySetResult();
            await StopAsync(host);
        }
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CapacityDenialRequiresAnAdvancedSettledSnapshot(bool renewal, bool alreadyFaulted)
    {
        using var deadline = Deadline(90);
        var token = deadline.Token;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DagEventStoreProbe();
        var (host, run) = await StartGatedRunAsync(gate, "capacity-newer-" + renewal, token, probe);
        var clock = new RecordingTimeProvider();
        var notifications = new DurableDagNotifications(probe,
            host.Services.GetRequiredService<DurableDagRunStore>(),
            host.Services.GetRequiredService<DurableDagHostIdentity>(), clock);
        var count = 0;
        probe.BeforeSubscription = async (subscription, cancellationToken) =>
        {
            if (subscription.RunId != run.RunId.Value) return;
            var attempt = Interlocked.Increment(ref count);
            if (attempt != (renewal ? 2 : 1)) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        probe.OverrideSubscription = subscription => subscription.RunId == run.RunId.Value &&
            Volatile.Read(ref count) >= (renewal ? 2 : 1)
            ? new DagRunSubscribeResultV1(DagRunSubscribeOutcomeV1.CapacityExceeded, subscription.AfterVersion)
            : null;
        try
        {
            var runs = host.Services.GetRequiredService<DurableDagRunStore>();
            if (alreadyFaulted) await FaultAsync(host, run.RunId.Value, token);
            var before = (await runs.ReadAsync(run.RunId.Value, token))!;
            var wait = notifications.WaitForChangeAsync(run.RunId.Value, before.StreamVersion, token).AsTask();
            if (renewal)
            {
                (await clock.FirstTimer.Task.WaitAsync(token)).Should().Be(TimeSpan.FromSeconds(8));
                clock.Advance(TimeSpan.FromSeconds(8));
            }
            await entered.Task.WaitAsync(token);
            if (alreadyFaulted)
            {
                before.State.Should().Be(DagRunStateV1.IntegrityFault);
            }
            else
            {
                probe.RewriteCheckpoint = checkpoint =>
                {
                    var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
                    options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
                    using var document = System.Text.Json.JsonDocument.Parse(checkpoint.Payload);
                    var original = System.Text.Json.JsonSerializer.Deserialize<DagRunSnapshotV1>(
                        document.RootElement.GetProperty("snapshot"), options)!;
                    var next = checkpoint.StreamVersion.Next();
                    var updated = original with { StreamVersion = next };
                    var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        aggregateKind = "dag-run-v1", version = 1, runId = updated.RunId,
                        streamVersion = next.Value, snapshot = updated
                    }, options);
                    return checkpoint with { StreamVersion = next, Payload = payload,
                        Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)).ToLowerInvariant() };
                };
                var after = (await runs.ReadAsync(run.RunId.Value, token))!;
                after.StreamVersion.Value.Should().BeGreaterThan(before.StreamVersion.Value);
            }
            release.TrySetResult();
            await Assert.ThrowsAsync<DurableDagObserverCapacityException>(() => wait);
        }
        finally
        {
            probe.RewriteCheckpoint = null;
            release.TrySetResult();
            gate.TrySetResult();
            await StopAsync(host);
        }
    }
    [Fact]
    public async Task ChildRechecksShareTimerAndBackoffAcrossStaggeredCallers()
    {
        using var deadline = Deadline(60);
        var token = deadline.Token;
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new DagEventStoreProbe();
        var (host, run) = await StartGatedRunAsync(gate, "child-observer-backoff", token, probe);
        var clock = new RecordingTimeProvider();
        var notifications = new DurableDagNotifications(probe,
            host.Services.GetRequiredService<DurableDagRunStore>(),
            host.Services.GetRequiredService<DurableDagHostIdentity>(), clock);
        try
        {
            using var firstObserver = notifications.ObserveChild(run.RunId.Value);
            var first = firstObserver.RecheckAsync(cancelled.Token).AsTask();
            clock.Delays.Should().ContainSingle().Which.TotalMilliseconds.Should().BeInRange(250, 300);
            using var secondObserver = notifications.ObserveChild(run.RunId.Value);
            var peer = secondObserver.RecheckAsync(token).AsTask();
            clock.Delays.Should().ContainSingle("staggered callers share the same pending recheck");
            await cancelled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            peer.IsCompleted.Should().BeFalse();
            clock.Advance(TimeSpan.FromSeconds(2));
            await peer.WaitAsync(token);

            var bounds = new[] { (400, 600), (800, 1200), (1600, 2000), (1600, 2000) };
            foreach (var (minimum, maximum) in bounds)
            {
                var next = secondObserver.RecheckAsync(token).AsTask();
                clock.Delays.Last().TotalMilliseconds.Should().BeInRange(minimum, maximum);
                clock.Advance(TimeSpan.FromSeconds(2));
                await next.WaitAsync(token);
            }
            clock.Delays.Should().HaveCount(5);
        }
        finally
        {
            gate.TrySetResult();
            await StopAsync(host);
        }
    }

    private sealed class RecordingTimeProvider : TimeProvider
    {
        private readonly FakeTimeProvider inner = new();
        internal List<TimeSpan> Delays { get; } = [];
        internal TaskCompletionSource<TimeSpan> FirstTimer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            FirstTimer.TrySetResult(dueTime);
            return timer;
        }
        internal void Advance(TimeSpan duration) => inner.Advance(duration);
    }
}
