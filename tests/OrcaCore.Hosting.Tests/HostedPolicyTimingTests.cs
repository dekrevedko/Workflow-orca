using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting.Services;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Hosting.Tests;

[Trait("AC", "AC-688")]
public sealed class HostedPolicyTimingTests
{
    [Fact]
    public async Task DiscoveryAndRecoveryHaveIndependentClocks()
    {
        using var limit = Deadline();
        var token = limit.Token;
        var clock = new Clock();
        var policy = new DurableHostPolicyOptions
        {
            ExpiredOwnerScanInterval = TimeSpan.FromMilliseconds(112),
            ContinuationPumpInterval = TimeSpan.FromMilliseconds(293)
        };
        var claims = new Claims();
        await using var host = Build(clock, policy, claims);
        var pump = Service<OrcaCoreContinuationPumpHostedService>(host);
        await pump.StartAsync(token);
        try
        {
            await claims.Requests.Reader.ReadAsync(token);
            var periods = new[] { await clock.Periods.Reader.ReadAsync(token), await clock.Periods.Reader.ReadAsync(token) };
            Assert.Contains(policy.ExpiredOwnerScanInterval, periods);
            Assert.Contains(policy.ContinuationPumpInterval, periods);
            clock.Time.Advance(policy.ContinuationPumpInterval - TimeSpan.FromMilliseconds(1));
            Assert.False(claims.Requests.Reader.TryPeek(out _));
            clock.Time.Advance(TimeSpan.FromMilliseconds(1));
            await claims.Requests.Reader.ReadAsync(token);
        }
        finally { await pump.StopAsync(token); }
    }

    [Theory]
    [InlineData(true, 1100)]
    [InlineData(false, 25000)]
    public async Task FirstStopStartsOneDrainEvenWhenTheOuterHostReturnsEarly(bool applicationFirst, int drainMs)
    {
        using var limit = Deadline();
        var token = limit.Token;
        using var outer = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var lifetime = new Lifetime();
        var clock = new Clock();
        var policy = drainMs == 25000 ? new DurableHostPolicyOptions()
            : new DurableHostPolicyOptions { ContinuationDrainTimeout = TimeSpan.FromMilliseconds(drainMs) };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claims = new Claims { OnClaim = () => release.Task };
        await using var host = Build(clock, policy, claims, lifetime);
        var pump = Service<OrcaCoreContinuationPumpHostedService>(host);
        await pump.StartAsync(token);
        try
        {
            var (_, drain) = await claims.Requests.Reader.ReadAsync(token);
            // The scheduler creates one disarmed resource wake timer before claiming work.
            Assert.Equal(Timeout.InfiniteTimeSpan, await clock.Delays.Reader.ReadAsync(token));
            Assert.False(clock.Delays.Reader.TryPeek(out _));
            Task? stop = null;
            if (applicationFirst) lifetime.StopApplication();
            else stop = pump.StopAsync(outer.Token);

            var timers = new[] { await clock.Delays.Reader.ReadAsync(token), await clock.Delays.Reader.ReadAsync(token) };
            Assert.Contains(TimeSpan.FromMilliseconds(drainMs), timers);
            Assert.Contains(TimeSpan.FromMilliseconds(drainMs + 4000), timers);
            clock.Time.Advance(TimeSpan.FromMilliseconds(100));
            if (applicationFirst) stop = pump.StopAsync(outer.Token);
            else lifetime.StopApplication();
            Assert.False(clock.Delays.Reader.TryPeek(out _));
            Assert.False(stop!.IsCompleted);
            outer.Cancel();
            await stop.WaitAsync(token);

            clock.Time.Advance(TimeSpan.FromMilliseconds(drainMs - 101));
            Assert.False(drain.IsCancellationRequested);
            clock.Time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.True(drain.IsCancellationRequested);
            clock.Time.Advance(TimeSpan.FromMilliseconds(3999));
            Assert.False(pump.ExecuteTask!.IsCompleted);
            clock.Time.Advance(TimeSpan.FromMilliseconds(1));
            await pump.ExecuteTask.WaitAsync(token);
            Assert.False(claims.Requests.Reader.TryPeek(out _));
        }
        finally
        {
            release.TrySetResult();
            await pump.StopAsync(token);
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
        public void Dispose() => stopping.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutboxUsesItsOwnCycleAndACancellableTransientDelay(bool workflowEvents)
    {
        using var limit = Deadline();
        var token = limit.Token;
        var clock = new Clock();
        var policy = new DurableHostPolicyOptions
        {
            OutboxPumpInterval = TimeSpan.FromMilliseconds(237),
            OutboxPumpBatchSize = 7,
            OutboxClaimLeaseDuration = TimeSpan.FromSeconds(41),
            TransientFailureBackoff = TimeSpan.FromMilliseconds(129)
        };
        var count = 0;
        var claims = new Claims { OnClaim = () => ++count > 1 ? Task.FromException(new IOException()) : Task.CompletedTask };
        await using var host = Build(clock, policy, claims);
        BackgroundService pump = workflowEvents ? Service<OrcaCoreWorkflowEventOutboxPumpHostedService>(host)
            : Service<OrcaCoreOutboxPumpHostedService>(host);
        await pump.StartAsync(token);
        try
        {
            var (request, _) = await claims.Requests.Reader.ReadAsync(token);
            Assert.Equal(policy.OutboxPumpBatchSize, request.MaxCount);
            Assert.Equal(policy.OutboxClaimLeaseDuration, request.LeaseDuration);
            Assert.Equal(policy.OutboxPumpInterval, await clock.Periods.Reader.ReadAsync(token));
            clock.Time.Advance(policy.OutboxPumpInterval - TimeSpan.FromMilliseconds(1));
            Assert.False(claims.Requests.Reader.TryPeek(out _));
            clock.Time.Advance(TimeSpan.FromMilliseconds(1));
            await claims.Requests.Reader.ReadAsync(token);
            Assert.Equal(policy.TransientFailureBackoff, await clock.Delays.Reader.ReadAsync(token));
        }
        finally { await pump.StopAsync(token); }
        Assert.True(pump.ExecuteTask!.IsCompleted);
    }

    private sealed class Transport : IWorkflowEventDispatcher
    {
        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent value, CancellationToken token) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task TimerSweepReachesTheProviderOnItsOwnCadence()
    {
        using var limit = Deadline();
        var token = limit.Token;
        var clock = new Clock();
        var policy = new DurableHostPolicyOptions { TimerSweepInterval = TimeSpan.FromMilliseconds(317) };
        await using var host = Build(clock, policy, new Claims());
        var timers = Service<OrcaCoreTimerHostedService>(host);
        await timers.StartAsync(token);
        try
        {
            Assert.Equal(policy.TimerSweepInterval, await clock.Periods.Reader.ReadAsync(token));
            // The InMemory scheduler reads its authority clock on every fenced claim,
            // including an empty turn. Only the timer service is running here.
            var observed = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
            clock.OnRead = at => observed.TrySetResult(at);
            clock.Time.Advance(policy.TimerSweepInterval - TimeSpan.FromMilliseconds(1));
            Assert.False(observed.Task.IsCompleted);
            clock.Time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(clock.Time.GetUtcNow(), await observed.Task.WaitAsync(token));
        }
        finally { await timers.StopAsync(token); }
    }

    [Fact]
    [Trait("AC", "AC-692")]
    public async Task HostedObservationsRemainIndependentOnOneSharedStore()
    {
        using var limit = Deadline();
        var token = limit.Token;
        var clock = new Clock();
        await using var shared = Build(clock, new(), new Claims());
        var store = shared.GetRequiredService<IWorkflowEventStore>();
        var instance = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var definition = DefinitionId.New();
        var stream = new WorkflowStreamId(instance);
        var occurred = clock.GetUtcNow() - TimeSpan.FromMinutes(2);
        var started = new WorkflowStartedEvent
        {
            EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = instance,
            CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = occurred,
            RootInstanceId = instance, DefinitionId = definition, DefinitionVersion = DefinitionVersion.Initial
        };
        await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = stream, ExpectedVersion = StreamVersion.Empty, Events = [started],
            ProjectionOperations =
            [
                new ProjectionWrite(instance, ProjectionOperationKind.UpsertSummary)
                {
                    InstanceSnapshot = new WorkflowProjectionSnapshot
                    {
                        InstanceId = instance, RootInstanceId = instance, DefinitionId = definition,
                        DefinitionVersion = DefinitionVersion.Initial, Status = WorkflowInstanceStatus.Running,
                        StreamVersion = 1, CreatedAt = occurred, UpdatedAt = occurred, LastActiveAt = occurred
                    }
                }
            ]
        }, token);
        var operations = shared.GetRequiredService<IWorkflowOperationalStore>();
        await OrcaCoreOperationalSweepHostedService.CollectOnceAsync(shared.GetRequiredService<IResourcePoolStore>(),
            operations, clock, token);
        Assert.Equal(0, (await operations.GetOperatorStatisticsAsync(token)).Pressure.StuckInstanceCount);
        await ObserveAsync(1, 1);
        await operations.RefreshStuckStateAsync(new(clock.GetUtcNow(), TimeSpan.FromSeconds(15)), token);
        await ObserveAsync(3, 0);
        await ObserveAsync(1, 1);
        Assert.Equal(started.EventId, Assert.Single(await store.LoadTailAsync(stream, StreamVersion.Empty, token)).EventId);

        async Task ObserveAsync(int minutes, long expected)
        {
            var logger = new SweepLog();
            var policy = new DurableHostPolicyOptions
            {
                StuckDetectionThreshold = TimeSpan.FromMinutes(minutes),
                OperationalSweepInterval = TimeSpan.FromMilliseconds(431)
            };
            await using var host = Build(clock, policy, new Claims(), configure: services =>
            {
                services.Replace(ServiceDescriptor.Singleton(store.GetType(), store));
                services.AddSingleton<Microsoft.Extensions.Logging.ILogger<OrcaCoreOperationalSweepHostedService>>(logger);
            });
            var sweep = Service<OrcaCoreOperationalSweepHostedService>(host);
            await sweep.StartAsync(token);
            try
            {
                Assert.Equal(policy.OperationalSweepInterval, await clock.Periods.Reader.ReadAsync(token));
                Assert.Equal(expected, logger.Count);
                Assert.Equal(expected == 0 ? null : policy.StuckDetectionThreshold.TotalMilliseconds, logger.Threshold);
            }
            finally { await sweep.StopAsync(token); }
        }
    }

    private sealed class SweepLog : Microsoft.Extensions.Logging.ILogger<OrcaCoreOperationalSweepHostedService>
    {
        internal long? Count { get; private set; }
        internal double? Threshold { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> fields) return;
            foreach (var (key, value) in fields)
            {
                if (key == "StuckCount") Count = (long?)value;
                if (key == "ThresholdMs") Threshold = (double?)value;
            }
        }
    }

    private static ServiceProvider Build(Clock clock, DurableHostPolicyOptions policy, Claims claims,
        IHostApplicationLifetime? lifetime = null, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddOrcaCoreInMemoryDurableProvider();
        services.AddSingleton<IWorkflowEventDispatcher>(new Transport());
        services.Replace(ServiceDescriptor.Singleton<IWorkflowOutboxStore>(claims));
        if (lifetime is not null) services.AddSingleton(lifetime);
        configure?.Invoke(services);
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("host-timing"), Pools = [] },
            ContinuationWorkerConcurrency = 1,
            OperatingPolicy = policy
        });
        return services.BuildServiceProvider();
    }

    private static T Service<T>(ServiceProvider host) where T : BackgroundService =>
        host.GetServices<IHostedService>().OfType<T>().Single();

    private static CancellationTokenSource Deadline()
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        return limit;
    }

    private sealed class Clock : TimeProvider
    {
        internal FakeTimeProvider Time { get; } = new();
        internal Channel<TimeSpan> Periods { get; } = Channel.CreateUnbounded<TimeSpan>();
        internal Channel<TimeSpan> Delays { get; } = Channel.CreateUnbounded<TimeSpan>();
        internal Action<DateTimeOffset>? OnRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            var at = Time.GetUtcNow();
            OnRead?.Invoke(at);
            return at;
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Time.CreateTimer(callback, state, dueTime, period);
            (period == Timeout.InfiniteTimeSpan ? Delays : Periods).Writer.TryWrite(dueTime);
            return timer;
        }
    }

    private sealed class Claims : IWorkflowOutboxStore
    {
        internal Channel<(OutboxClaimRequest Request, CancellationToken Drain)> Requests { get; } =
            Channel.CreateUnbounded<(OutboxClaimRequest, CancellationToken)>();
        internal Func<Task> OnClaim { get; init; } = () => Task.CompletedTask;
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            Requests.Writer.TryWrite((request, token));
            await OnClaim();
            return [];
        }
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int count, CancellationToken token) => throw new NotSupportedException();
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => throw new NotSupportedException();
    }
}
