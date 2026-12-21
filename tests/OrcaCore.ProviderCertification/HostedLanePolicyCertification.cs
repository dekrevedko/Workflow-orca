using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryLanePolicyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-691")]
    public Task HostedRequestsAndExpiry(bool grouped) =>
        HostedLanePolicyCertification.VerifyAsync(s => s.AddOrcaCoreInMemoryDurableProvider(), grouped, sameStore: true);
}

public static class HostedLanePolicyCertification
{
    private const string Start = "dag-child-start-v1", Join = "dag-child-join-v1", Cancel = "dag-child-cancel-v1",
        Ready = "dag-run-ready-v1", Lifecycle = "workflow-completed", Plan = "billing/v1";

    public static async Task VerifyAsync(Action<IServiceCollection> register, bool grouped, bool sameStore = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var clock = new Clock();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var services = builder.Services;
        register(services);
        var failures = new CycleFailures();
        services.AddSingleton<ILoggerProvider>(failures);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IMessageDispatcher>(new Sink());
        services.AddSingleton<IWorkflowEventDispatcher>(new Sink());
        var factory = services.Single(d => d.ServiceType == typeof(IWorkflowOutboxStore)).ImplementationFactory!;
        var timers = services.Single(d => d.ServiceType == typeof(ITimerScheduler)).ImplementationFactory!;
        IWorkflowOutboxStore store = null!;
        services.AddSingleton<IWorkflowOutboxStore>(provider =>
        {
            store = (IWorkflowOutboxStore)factory(provider);
            Assert.IsAssignableFrom<IGroupedContinuationClaims>(store);
            return grouped ? new Grouped(store) : new ContinuationHost.ClaimProbe(store);
        });
        services.AddSingleton<ITimerScheduler>(provider => new TimerProbe((IFencedTimerScheduler)timers(provider)));
        var policy = new DurableHostPolicyOptions
        {
            OutboxPumpBatchSize = 11, OutboxPumpInterval = TimeSpan.FromSeconds(41),
            OutboxClaimLeaseDuration = TimeSpan.FromMilliseconds(1201),
            ContinuationPumpBatchSize = 6, ContinuationPumpInterval = TimeSpan.FromSeconds(43),
            ContinuationClaimLeaseDuration = TimeSpan.FromMilliseconds(2302),
            TimerSweepBatchSize = 13, TimerSweepInterval = TimeSpan.FromSeconds(47),
            TimerClaimLeaseDuration = TimeSpan.FromMilliseconds(3403),
            OperationalSweepInterval = TimeSpan.FromSeconds(53)
        };
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("policy"), Pools = [] },
            ContinuationMaxRecordsPerClaim = grouped ? 4 : 9,
            OperatingPolicy = policy
        });
        services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });
        using var host = builder.Build();
        var probe = (ContinuationHost.ClaimProbe)host.Services.GetRequiredService<IWorkflowOutboxStore>();
        var timer = (TimerProbe)host.Services.GetRequiredService<ITimerScheduler>();
        await host.StartAsync(token);
        try
        {
            while (probe.Requests.Count < 5 || timer.Requests.IsEmpty ||
                   clock.Periods.Count(x => x == policy.OutboxPumpInterval) < 4 ||
                   !clock.Periods.Contains(policy.ContinuationPumpInterval) ||
                   !clock.Periods.Contains(policy.TimerSweepInterval) || !clock.Periods.Contains(policy.OperationalSweepInterval))
            {
                // Fake time cannot complete a cycle backoff. Surface the original
                // service exception instead of waiting for the real-time watchdog.
                if (failures.First is { } error)
                    throw new InvalidOperationException("A hosted lane failed during discovery.", error);
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, token);
            }
        }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested &&
                                                        !TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Hosted discovery observed {probe.Requests.Count} outbox reads, {timer.Requests.Count} timer reads " +
                $"and these periods in milliseconds [{string.Join(", ", clock.Periods.Select(p => p.TotalMilliseconds))}].",
                failures.First ?? error);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        Assert.Null(failures.First);
        Assert.Contains(policy.TimerSweepInterval, clock.Periods);
        Assert.Contains(policy.ContinuationPumpInterval, clock.Periods);
        var due = Assert.Single(timer.Requests);
        Assert.Equal((policy.TimerSweepBatchSize, policy.TimerClaimLeaseDuration), due);
        var lifecycle = Assert.Single(probe.Requests, r => r.KindSelector?.Exclude != null);
        Assert.True(lifecycle.KindSelector!.Exclude!.SetEquals(
            [OutboxKinds.Continue, OutboxKinds.WorkflowEvent, Start, Join, Cancel, Ready]));
        OutboxClaimRequest Find(params string[] kinds) =>
            Assert.Single(probe.Requests, r => r.KindSelector?.Include?.SetEquals(kinds) == true);
        var children = Find(Start, Join, Cancel);
        var ready = Find(Ready);
        Assert.Null(children.RecipientHostId);
        Assert.NotNull(ready.RecipientHostId);
        var events = Find(OutboxKinds.WorkflowEvent);
        Assert.NotNull(events.Capabilities);
        var ordinary = Find(OutboxKinds.Continue);
        Assert.Equal(grouped, ordinary.Grouping is not null);
        Assert.Equal(grouped ? 4 : 6, ordinary.MaxCount);
        Assert.Equal(policy.ContinuationClaimLeaseDuration, ordinary.LeaseDuration);
        Assert.All(new[] { lifecycle, events, children, ready }, r =>
        {
            Assert.Equal(policy.OutboxPumpBatchSize, r.MaxCount);
            Assert.Equal(policy.OutboxClaimLeaseDuration, r.LeaseDuration);
            Assert.Null(r.Grouping);
        });

        // Replay the observed selections with the hosted consumers stopped so a
        // competing client can probe both sides of the persisted expiry exactly.
        var clients = new ServiceCollection();
        if (!sameStore) register(clients);
        await using var replacement = clients.BuildServiceProvider();
        IWorkflowOutboxStore Peer() => sameStore ? store : replacement.GetRequiredService<IWorkflowOutboxStore>();
        var log = host.Services.GetRequiredService<IWorkflowEventStore>();
        var now = ProviderNativeFaultCertification.Now;
        EventStoreCertificationTests.SetClaimClock(store, () => now);
        var tick = TimeSpan.FromMilliseconds(1);
        var shorter = TimeSpan.FromMilliseconds(503);
        var execution = GroupedContinuationProbe.Request(host.Services, Plan, 1, 0, 1, 1).Capabilities!;
        var continuationId = InstanceId.Parse(Guid.CreateVersion7().ToString());
        foreach (var (kind, claim) in new[] { (Lifecycle, lifecycle), (OutboxKinds.WorkflowEvent, events),
                     (Start, children), (Join, children), (Cancel, children), (Ready, ready),
                     (OutboxKinds.Continue, ordinary with { Capabilities = execution }), (Lifecycle, lifecycle with { KindSelector = null }) })
        {
            var legacy = claim.KindSelector is null;
            var id = OutboxRecordId.New();
            var batch = kind == OutboxKinds.Continue
                ? GroupedContinuationProbe.Batch(continuationId, Plan, new OutboxWrite(id, kind,
                    new DurableContinuationSignal { InstanceId = continuationId, OccurredAt = now }.Serialize()))
                : new ProviderCommitBatch
                {
                    StreamId = new(InstanceId.Parse(Guid.CreateVersion7().ToString())),
                    ExpectedVersion = StreamVersion.Empty, OutboxRecords = [new OutboxWrite(id, kind, [1])]
                };
            Assert.True((await log.AppendAsync(batch, token)).IsSuccess);
            var first = Assert.Single(legacy ? await store.ClaimAsync(1, token) : await store.ClaimAsync(claim, token));
            Assert.Equal(id, first.OutboxRecordId);
            Assert.Equal(1, first.DispatchAttempt);
            var peer = Peer();
            EventStoreCertificationTests.SetClaimClock(peer, () => now);
            var next = claim with { LeaseDuration = shorter, ClaimedAt = now.AddDays(1) };
            now += (legacy ? TimeSpan.FromMinutes(5) : claim.LeaseDuration) - tick;
            Assert.Empty(await peer.ClaimAsync(next, token));
            now += tick;
            var second = Assert.Single(await peer.ClaimAsync(next, token));
            Assert.Equal(id, second.OutboxRecordId);
            Assert.Equal(2, second.DispatchAttempt);
            Assert.False(await store.ReleaseAsync(id, 1, token));
            Assert.False(await store.MarkAsync(id, 1, OutboxRecordState.Dispatched, token));
            Assert.False(await store.MarkPoisonedAsync(id, 1, "stale", null, token));
            now += shorter - tick;
            Assert.Empty(await store.ClaimAsync(claim, token));
            now += tick;
            var third = Assert.Single(await store.ClaimAsync(claim, token));
            Assert.Equal(id, third.OutboxRecordId);
            Assert.Equal(3, third.DispatchAttempt);
            Assert.False(await peer.MarkAsync(id, 2, OutboxRecordState.Dispatched, token));
            Assert.True(await store.MarkAsync(id, 3, OutboxRecordState.Dispatched, token));
        }

        var timerId = new TimerId(Guid.CreateVersion7());
        var instance = InstanceId.Parse(Guid.CreateVersion7().ToString());
        Assert.True((await log.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(instance), ExpectedVersion = StreamVersion.Empty,
            TimerSchedules = [new TimerScheduleRequest
            {
                TimerId = timerId, InstanceId = instance, CommandId = CommandId.New(), FireAt = now, WakeupName = "test"
            }]
        }, token)).IsSuccess);
        var firstTimer = (IFencedTimerScheduler)store;
        var nextTimer = (IFencedTimerScheduler)Peer();
        var a = Assert.Single(await firstTimer.ClaimTimersAsync(due.Max, due.Lease, token));
        now += due.Lease - tick;
        Assert.Empty(await nextTimer.ClaimTimersAsync(1, shorter, token));
        now += tick;
        var b = Assert.Single(await nextTimer.ClaimTimersAsync(1, shorter, token));
        Assert.Equal(timerId, b.Command.TimerId);
        Assert.NotEqual(a.Attempt, b.Attempt);
        Assert.False(await firstTimer.SettleTimerAsync(a, true, token));
        Assert.False(await firstTimer.SettleTimerAsync(a, false, token));
        now += shorter - tick;
        Assert.Empty(await firstTimer.ClaimTimersAsync(due.Max, due.Lease, token));
        now += tick;
        var c = Assert.Single(await firstTimer.ClaimTimersAsync(due.Max, due.Lease, token));
        Assert.Equal(timerId, c.Command.TimerId);
        Assert.NotEqual(b.Attempt, c.Attempt);
        Assert.False(await nextTimer.SettleTimerAsync(b, true, token));
        Assert.True(await firstTimer.SettleTimerAsync(c, true, token));

        var otherLog = sameStore ? log : replacement.GetRequiredService<IWorkflowEventStore>();
        var authority = (IInstanceAuthorityStore)log;
        var recovery = (IWorkerRecoverySelection)otherLog;
        var stream = continuationId.Value;
        var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(stream, (row, time) =>
            row.Take(Guid.NewGuid(), "policy", time, InstanceControl.None, driving: true), token));
        now += TimeSpan.FromSeconds(30) - tick;
        Assert.Empty(await recovery.DiscoverEligibleAsync(execution, 1, token));
        now += tick;
        Assert.Equal(stream, Assert.Single(await recovery.DiscoverEligibleAsync(execution, 1, token)));
        var fresh = Assert.IsType<ExecutionGrant>(await ((IInstanceAuthorityStore)otherLog).UpdateAuthorityAsync(stream,
            (row, time) => row.Take(Guid.NewGuid(), "policy", time, InstanceControl.None, driving: true), token));
        Assert.True(fresh.Epoch > grant.Epoch);
        Assert.False(await authority.UpdateAuthorityAsync(stream, (row, time) => row.Release(grant, time, false), token));
    }

    private sealed class CycleFailures : ILoggerProvider, ILogger
    {
        private Exception? first;
        internal Exception? First => Volatile.Read(ref first);
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;

        public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level) && exception is not null)
                Interlocked.CompareExchange(ref first, exception, null);
        }
    }

    private sealed class Clock : FakeTimeProvider
    {
        public ConcurrentQueue<TimeSpan> Periods { get; } = new();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Periods.Enqueue(period);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class Grouped(IWorkflowOutboxStore store) : ContinuationHost.ClaimProbe(store), IGroupedContinuationClaims;

    private sealed class TimerProbe(IFencedTimerScheduler inner) : IFencedTimerScheduler
    {
        public ConcurrentQueue<(int Max, TimeSpan Lease)> Requests { get; } = new();
        public InstanceAuthorityClock InstanceAuthorityClock => inner.InstanceAuthorityClock;
        public Task<IReadOnlyList<TimerClaim>> ClaimTimersAsync(int max, TimeSpan lease, CancellationToken token)
        {
            Requests.Enqueue((max, lease));
            return inner.ClaimTimersAsync(max, lease, token);
        }
        public Task<bool> SettleTimerAsync(TimerClaim claim, bool complete, CancellationToken token) =>
            inner.SettleTimerAsync(claim, complete, token);
    }

    private sealed class Sink : IMessageDispatcher, IWorkflowEventDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => throw new InvalidOperationException();
        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent outboundEvent, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
    }
}
