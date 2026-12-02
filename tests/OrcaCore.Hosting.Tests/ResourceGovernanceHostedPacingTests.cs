using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Hosting.Services;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;
using ProjectionSnapshot = OrcaCore.Abstractions.Providers.WorkflowProjectionSnapshot;

namespace OrcaCore.Hosting.Tests;

public sealed class ResourceGovernanceHostedPacingTests
{
    private static readonly TimeSpan Backoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class Trace
    {
        private long order;
        internal readonly ConcurrentQueue<object> Rows = new();
        internal void Add(string kind, object? value) => Rows.Enqueue(new { order = Interlocked.Increment(ref order), kind, value });
    }
    private sealed class TimerRow(int id, DateTimeOffset at, TimeSpan due, TimeSpan period)
    {
        internal readonly int Id = id;
        internal readonly DateTimeOffset At = at;
        internal readonly TimeSpan Due = due, Period = period;
        internal int Fired, Disposed;
        internal object Snapshot() => new { Id, At, Due, Period, Fired, Disposed };
    }
    private sealed class ObservedClock(Trace trace) : TimeProvider
    {
        private readonly FakeTimeProvider clock = new(Start);
        internal readonly ConcurrentQueue<TimerRow> Timers = new();
        internal readonly TaskCompletionSource<TimerRow> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<TimerRow> Second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
        public override long GetTimestamp() => clock.GetTimestamp();
        public override long TimestampFrequency => clock.TimestampFrequency;
        internal void Advance(TimeSpan duration) { trace.Add("advance", new { before = GetUtcNow(), duration }); clock.Advance(duration); }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var row = new TimerRow(Timers.Count + 1, GetUtcNow(), dueTime, period);
            var timer = clock.CreateTimer(value => { Interlocked.Increment(ref row.Fired); trace.Add("timer-fired", row.Snapshot()); callback(value); }, state, dueTime, period);
            Timers.Enqueue(row); trace.Add("timer-created", row.Snapshot());
            if (row.Id == 1) First.TrySetResult(row); else if (row.Id == 2) Second.TrySetResult(row);
            return new ObservedTimer(timer, row, trace);
        }
    }
    private sealed class ObservedTimer(ITimer inner, TimerRow row, Trace trace) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) { trace.Add("timer-change", new { row.Id, dueTime, period }); return inner.Change(dueTime, period); }
        public void Dispose() { inner.Dispose(); Interlocked.Exchange(ref row.Disposed, 1); trace.Add("timer-disposed", row.Snapshot()); }
        public async ValueTask DisposeAsync() { await inner.DisposeAsync(); Interlocked.Exchange(ref row.Disposed, 1); trace.Add("timer-disposed", row.Snapshot()); }
    }
    private sealed class SweepGovernance(ICheckpointGuardedResourceGovernanceStore inner, ObservedClock clock, Trace trace) : ICheckpointGuardedResourceGovernanceStore
    {
        internal bool Hosted;
        internal int Arm, Failures, HostedReads, HostedAppends;
        internal readonly TaskCompletionSource ReadAfterFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<ResourceGovernanceHead> LoadLatestAsync(ResourceGovernancePartitionId partition, CancellationToken ct = default)
        {
            if (Hosted)
            {
                Interlocked.Increment(ref HostedReads);
                if (Interlocked.Exchange(ref Arm, 0) != 0)
                {
                    Interlocked.Increment(ref Failures); trace.Add("expiry-storage-read-failed", new { partition, at = clock.GetUtcNow(), HostedReads });
                    throw new IOException("R07 controlled expiry governance-read failure.");
                }
                if (Failures > 0) ReadAfterFailure.TrySetResult();
            }
            var result = await inner.LoadLatestAsync(partition, ct);
            if (Hosted) trace.Add("native-latest-read", new { partition, at = clock.GetUtcNow(), result.Version, result.Record?.Checksum });
            return result;
        }
        public ValueTask<ResourceGovernanceStream> LoadAsync(ResourceGovernancePartitionId partition, CancellationToken ct = default) => inner.LoadAsync(partition, ct);
        public async ValueTask<ResourceGovernanceAppendResult> AppendAsync(ResourceGovernancePartitionId partition, long expected,
            IReadOnlyList<ResourceGovernanceRecord> records, CancellationToken ct = default)
        { var result = await inner.AppendAsync(partition, expected, records, ct); Observe(partition, expected, records, result); return result; }
        public async ValueTask<ResourceGovernanceAppendResult> AppendIfCurrentAsync(ResourceGovernancePartitionId partition, long expected,
            IReadOnlyList<ResourceGovernanceRecord> records, IReadOnlyDictionary<InstanceId, long> checkpoints, CancellationToken ct = default)
        { var result = await inner.AppendIfCurrentAsync(partition, expected, records, checkpoints, ct); Observe(partition, expected, records, result); return result; }
        public async ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
            ResourceGovernancePartitionId partition, long expected, IReadOnlyList<ResourceGovernanceRecord> records,
            InstanceId instance, long workflowVersion, CancellationToken ct)
        {
            var result = await inner.AppendIfWorkflowHeadCurrentAsync(partition, expected, records, instance, workflowVersion, ct);
            Observe(partition, expected, records, result);
            return result;
        }

        private void Observe(ResourceGovernancePartitionId partition, long expected, IReadOnlyList<ResourceGovernanceRecord> records, ResourceGovernanceAppendResult result)
        {
            if (!Hosted) return; Interlocked.Increment(ref HostedAppends);
            trace.Add("native-append", new { partition, expected, at = clock.GetUtcNow(), result = JsonSerializer.SerializeToElement(result, result.GetType()),
                records = records.Select(row => new { row.Sequence, row.Checksum, operation = Operation(row) }) });
            static string? Operation(ResourceGovernanceRecord row)
            { using var raw = JsonDocument.Parse(row.Payload); return raw.RootElement.GetProperty("Operation").GetString(); }
        }
    }
    private sealed class RecoveryProjection(IWorkflowProjectionStore inner, SweepGovernance probe, ObservedClock clock, Trace trace) : IWorkflowProjectionStore
    {
        internal int Discoveries;
        public Task ApplyAsync(IReadOnlyList<ProjectionWrite> writes, CancellationToken ct) => inner.ApplyAsync(writes, ct);
        public Task<Option<ProjectionSnapshot>> GetAsync(InstanceId instance, CancellationToken ct) => inner.GetAsync(instance, ct);
        public Task<IReadOnlyList<ProjectionSnapshot>> FindActiveWaitsAsync(DefinitionId? definition, EventName name, CorrelationId key, CancellationToken ct) => inner.FindActiveWaitsAsync(definition, name, key, ct);
        public async Task<IReadOnlyList<ProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(CancellationToken ct)
        {
            var result = await inner.ListLeaseRecoveryCandidatesAsync(ct); Assert.Empty(result);
            trace.Add("native-empty-discovery", new { at = clock.GetUtcNow(), ordinal = ++Discoveries });
            if (Discoveries == 1) { Assert.True(probe.HostedReads > 0); probe.Arm = 1; trace.Add("arm-next-expiry-read", new { at = clock.GetUtcNow() }); }
            return result;
        }
    }
    private sealed class SweepLogger(ObservedClock clock, Trace trace) : ILogger<OrcaCoreOperationalSweepHostedService>
    {
        internal readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Failures, Successes;
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            trace.Add("log", new { at = clock.GetUtcNow(), id = id.Id, level, message = formatter(state, exception), exception = exception?.GetType().FullName });
            if (id.Id == 1901) { Assert.IsType<IOException>(exception); Failures++; }
            if (id.Id == 1801) { Successes++; Completed.TrySetResult(); }
        }
    }
    private sealed class ObservedOperations(IWorkflowOperationalStore inner, ObservedClock clock, Trace trace) : IWorkflowOperationalStore
    {
        internal int Refreshes, Reads;
        internal WorkflowOperatorStatisticsRequest? Request;
        internal WorkflowOperatorStatistics? Result;
        public async Task RefreshStuckStateAsync(WorkflowOperatorStatisticsRequest request, CancellationToken ct)
        { await inner.RefreshStuckStateAsync(request, ct); Request = request; Refreshes++; trace.Add("native-statistics-refresh", new { at = clock.GetUtcNow(), request }); }
        public async Task<WorkflowOperatorStatistics> GetOperatorStatisticsAsync(CancellationToken ct)
        { var result = await inner.GetOperatorStatisticsAsync(ct); Result = result; Reads++; trace.Add("native-statistics-read", new { at = clock.GetUtcNow(), result }); return result; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OperationalSweep_FailurePacing(bool stopDuringDelay)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30)); var ct = deadline.Token;
        var trace = new Trace(); var clock = new ObservedClock(trace);
        await using var backing = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>();
        var native = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        var probe = new SweepGovernance((ICheckpointGuardedResourceGovernanceStore)native, clock, trace);
        var partition = ResourceGovernancePartitionId.Create("hosted-pacing-" + Guid.CreateVersion7().ToString("N"));
        var name = ResourcePoolName.Create("database");
        var resourceOptions = new DurableResourcePoolOptions { PartitionId = partition, Pools = [DurableResourcePoolDefinition.Create(name, 1, TimeSpan.FromSeconds(1))] };
        var nativeServices = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(native.GetType(), native).AddSingleton<IDurableResourceGovernanceStore>(probe);
        nativeServices.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = resourceOptions
            });
        await using var root = nativeServices.BuildServiceProvider();
        var pools = root.GetRequiredService<IResourcePoolStore>();
        Assert.Equal("SerializedResourceGovernanceAggregate", pools.GetType().Name);
        var owner = InstanceId.Parse(Guid.CreateVersion7().ToString()); var rival = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var held = Assert.Single((await pools.AcquireAsync(new(owner, "owner", [new(name.Value, 1)], Start, null), ct)).Tickets);
        var queued = (await pools.AcquireAsync(new(rival, "rival", [new(name.Value, 1)], Start, null), ct)).QueuedWaiter!;
        Assert.Equal(Start + TimeSpan.FromSeconds(1), held.ReviewDeadline); Assert.NotNull(queued);
        var verification = new SerializedResourceGovernanceAggregate(native, resourceOptions, workflow);
        var initial = await native.LoadLatestAsync(partition, ct); var before = initial.Record!.Payload.ToArray();
        var projection = new RecoveryProjection(root.GetRequiredService<IWorkflowProjectionStore>(), probe, clock, trace);
        var logger = new SweepLogger(clock, trace);
        var operations = new ObservedOperations(root.GetRequiredService<IWorkflowOperationalStore>(), clock, trace);
        using var service = ActivatorUtilities.CreateInstance<OrcaCoreOperationalSweepHostedService>(root, pools, workflow, projection,
            operations,
            Options.Create(new DurableHostedServiceOptions { OperationalSweepInterval = Interval, TransientFailureBackoff = Backoff, StuckDetectionThreshold = TimeSpan.FromSeconds(3) }), clock, logger);
        using var host = new HostBuilder().ConfigureServices(services => services.AddSingleton<IHostedService>(service)).Build();
        Exception? primary = null; var stopped = false;
        try
        {
            probe.Hosted = true; await host.StartAsync(ct);
            var firstWinner = await Task.WhenAny(clock.First.Task, service.ExecuteTask!).WaitAsync(ct);
            Assert.True(firstWinner == clock.First.Task, "R07.HostedFailureInstallsDelay:");
            var delay = await clock.First.Task;
            Assert.True(delay.At == Start && delay.Due == Backoff && delay.Period == Timeout.InfiniteTimeSpan, "R07.HostedFailureInstallsDelay:");
            Assert.Equal(1, probe.Failures); Assert.Equal(1, logger.Failures); Assert.Equal(1, projection.Discoveries);
            Assert.Equal(0, operations.Reads); Assert.Equal(0, operations.Refreshes);
            await SameUnmarkedAsync("failure-delay-installed");
            if (stopDuringDelay)
            {
                var readsBeforeStop = probe.HostedReads; var discoveryBeforeStop = projection.Discoveries; var timersBeforeStop = clock.Timers.Count;
                await StopAsync(); stopped = true;
                Assert.Equal(readsBeforeStop, probe.HostedReads); Assert.Equal(discoveryBeforeStop, projection.Discoveries);
                Assert.Equal(timersBeforeStop, clock.Timers.Count); Assert.Single(clock.Timers);
                Assert.Equal(0, delay.Fired); Assert.Equal(1, delay.Disposed);
                Assert.Equal(Start, clock.GetUtcNow());
                var reads = probe.HostedReads; clock.Advance(Backoff + Interval + Interval);
                Assert.Equal(reads, probe.HostedReads); Assert.Equal(0, logger.Successes);
                Assert.Equal(0, operations.Reads); Assert.Equal(0, operations.Refreshes); Assert.Equal(discoveryBeforeStop, projection.Discoveries);
                Assert.Equal(timersBeforeStop, clock.Timers.Count); Assert.Equal(1, logger.Failures);
                await SameUnmarkedAsync("stopped-delay-no-late-work");
            }
            else
            {
                var reads = probe.HostedReads; clock.Advance(Backoff - TimeSpan.FromSeconds(1));
                Assert.Equal(reads, probe.HostedReads); await SameUnmarkedAsync("before-backoff-due");
                clock.Advance(TimeSpan.FromSeconds(1));
                var next = await Task.WhenAny(clock.Second.Task, probe.ReadAfterFailure.Task, service.ExecuteTask!).WaitAsync(ct);
                Assert.True(next == clock.Second.Task && !probe.ReadAfterFailure.Task.IsCompleted && reads == probe.HostedReads, "R07.HostedBackoffDoesNotRetryImmediately:");
                var periodic = await clock.Second.Task;
                Assert.True(periodic.At == Start + Backoff && periodic.Due == Interval && periodic.Period == Interval, "R07.HostedPeriodicStartsAfterBackoff:");
                Assert.Equal(reads, probe.HostedReads); await SameUnmarkedAsync("backoff-ended-periodic-installed");
                clock.Advance(Interval - TimeSpan.FromSeconds(1)); Assert.Equal(reads, probe.HostedReads);
                await SameUnmarkedAsync("before-first-periodic-due");
                clock.Advance(TimeSpan.FromSeconds(1));
                await Task.WhenAny(logger.Completed.Task, service.ExecuteTask!).WaitAsync(ct);
                Assert.True(logger.Completed.Task.IsCompletedSuccessfully, "R07.HostedPeriodicRecoversNativeSweep:");
                var after = await native.LoadLatestAsync(partition, ct);
                Assert.Equal(initial.Version + 1, after.Version); Assert.Equal(1, probe.HostedAppends);
                using var raw = JsonDocument.Parse(after.Record!.Payload);
                Assert.Equal("tickets-review-marked", raw.RootElement.GetProperty("Operation").GetString());
                var expired = Assert.Single(raw.RootElement.GetProperty("State").GetProperty("ExpiredTickets").EnumerateArray());
                Assert.Equal(held.TicketId.ToString("N"), expired.GetProperty("TicketId").GetString());
                Assert.Equal(Start + Backoff + Interval, expired.GetProperty("ExpiredAt").GetDateTimeOffset());
                var actual = (await verification.GetPoolAsync(name.Value, ct)).Value;
                Assert.Equal(held with { ReviewMarked = true }, Assert.Single(actual.HeldTickets));
                Assert.Equal(JsonSerializer.Serialize(queued), JsonSerializer.Serialize(Assert.Single(actual.QueuedWaiters))); Assert.Equal(0, actual.AvailableCapacity);
                Assert.Equal(1, actual.Capacity); Assert.Equal(1, operations.Refreshes); Assert.Equal(1, operations.Reads);
                Assert.Equal(Start + Backoff + Interval, operations.Request!.ObservedAt); Assert.Equal(TimeSpan.FromSeconds(3), operations.Request.StuckThreshold);
                Assert.Equal((await root.GetRequiredService<IWorkflowOperationalStore>().GetOperatorStatisticsAsync(ct)).ProviderName, operations.Result!.ProviderName);
                Assert.Equal(1, delay.Fired); Assert.Equal(1, delay.Disposed); Assert.Equal(1, periodic.Fired); Assert.Equal(1, logger.Failures);
                Assert.Equal(Start + Backoff + Interval, clock.GetUtcNow()); Assert.Equal(1, logger.Successes);
                trace.Add("native-success-frame", new { at = clock.GetUtcNow(), after.Version, after.Record.Checksum,
                    payload = Convert.ToBase64String(after.Record.Payload.Span), pool = actual });
                await StopAsync(); stopped = true; Assert.Equal(1, periodic.Disposed);
                var stable = await native.LoadLatestAsync(partition, ct); var stopReads = probe.HostedReads;
                clock.Advance(Interval + Backoff); Assert.Equal(stopReads, probe.HostedReads);
                Assert.Equal(stable.Version, (await native.LoadLatestAsync(partition, ct)).Version);
                Assert.Equal(stable.Record!.Payload.ToArray(), (await native.LoadLatestAsync(partition, ct)).Record!.Payload.ToArray());
            }
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            if (!stopped)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await host.StopAsync(stop.Token); } catch (OperationCanceledException) { }
                if (service.ExecuteTask?.IsCompleted != true)
                {
                    trace.Add("failure-only-cleanup-clock-drain", null); clock.Advance(Backoff + Interval + Interval);
                    using var join = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await service.ExecuteTask!.WaitAsync(join.Token); }
                    catch (OperationCanceledException) when (service.ExecuteTask?.IsCompleted == true) { }
                    catch (Exception) when (primary is not null && service.ExecuteTask?.IsCompleted == true) { }
                    catch (Exception cleanup)
                    {
                        trace.Add("cleanup-failure", new { type = cleanup.GetType().FullName, cleanup.Message, joined = service.ExecuteTask?.IsCompleted });
                        if (primary is null) throw;
                    }
                }
            }
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-hosted-pacing-result", stopDuringDelay,
                cleanupJoined = service.ExecuteTask?.IsCompleted == true, status = service.ExecuteTask?.Status.ToString(), at = clock.GetUtcNow(),
                probe.Failures, probe.HostedReads, probe.HostedAppends, projection.Discoveries, successes = logger.Successes,
                statistics = new { operations.Refreshes, operations.Reads, operations.Request, operations.Result },
                timers = clock.Timers.Select(row => row.Snapshot()), observations = trace.Rows }));
        }

        async Task StopAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await host.StopAsync(limit.Token); } catch (OperationCanceledException) { }
            Assert.True(service.ExecuteTask?.IsCompleted == true && !service.ExecuteTask.IsFaulted && !limit.IsCancellationRequested, "R07.HostedStopJoinsWithoutClockAdvance:");
            trace.Add("host-service-joined", new { at = clock.GetUtcNow(), status = service.ExecuteTask!.Status.ToString(),
                stopDeadlineExpired = limit.IsCancellationRequested, timers = clock.Timers.Select(row => row.Snapshot()) });
        }
        async Task SameUnmarkedAsync(string label)
        {
            var actual = await native.LoadLatestAsync(partition, ct);
            Assert.Equal(initial.Version, actual.Version); Assert.Equal(before, actual.Record!.Payload.ToArray()); Assert.Equal(0, probe.HostedAppends);
            // Verification uses a separate native-backed manager, never the fault-armed observed store.
            using var state = JsonDocument.Parse(actual.Record.Payload);
            var ticket = Assert.Single(state.RootElement.GetProperty("State").GetProperty("Tickets").EnumerateArray());
            Assert.False(ticket.GetProperty("ReviewMarked").GetBoolean()); Assert.Equal(held.TicketId.ToString("N"), ticket.GetProperty("TicketId").GetString());
            Assert.Single(state.RootElement.GetProperty("State").GetProperty("Waiters").EnumerateArray());
            trace.Add("native-unmarked-frame", new { label, actual.Version, actual.Record.Checksum, payload = Convert.ToBase64String(actual.Record.Payload.Span) });
        }
    }
}
