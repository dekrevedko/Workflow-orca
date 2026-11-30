using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using OrcaCore.Hosting.Tests;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class WorkflowWaitCost
{
    private const int SteadyTicks = 5;
    public const int ReaderPoolSize = 16;
    private static readonly TimeSpan Recheck = TimeSpan.FromSeconds(1);

    public static async Task MeasureAsync(string provider, int waiters, Func<string, IServiceCollection> servicesForHost,
        CancellationToken testToken)
    {
        var outputFile = Environment.GetEnvironmentVariable("ORCA_WORKFLOW_COST_OUTPUT")
            ?? throw new InvalidOperationException("Set ORCA_WORKFLOW_COST_OUTPUT to this provider's JSONL output path.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        var clock = new RecheckClock();
        var reads = new ReadCounts();
        var group = Guid.NewGuid().ToString("N");
        var readerServices = servicesForHost("wfc-reader-" + group);
        var writerServices = servicesForHost("wfc-writer-" + group);
        readerServices.AddSingleton<TimeProvider>(clock);
        Decorate<IWorkflowProjectionStore>(readerServices, underlying => new CountingProjections(underlying, reads));
        Decorate<IWorkflowEventStore>(readerServices, underlying => new DagEventStoreProbe
        {
            Inner = underlying,
            AfterCheckpointRead = _ =>
            {
                Interlocked.Increment(ref reads.Checkpoints);
                return Task.CompletedTask;
            }
        });
        await using var reader = BuildHost(readerServices);
        await using var writer = BuildHost(writerServices);
        Assert.NotSame(((DagEventStoreProbe)reader.GetRequiredService<IWorkflowEventStore>()).Inner,
            writer.GetRequiredService<IWorkflowEventStore>());

        var contract = WorkflowEventContract.Create(EventName.Create("approval"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("approval-" + group);
        var builder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(value => value);
        builder.Wait(contract, _ => correlation);
        var workflow = builder.End(s => s.Value + 1).Build();
        var remoteDefinition = writer.GetRequiredService<IWorkflowDefinitionRegistry>().Register(workflow).GetHandleOrThrow();
        var remote = (await remoteDefinition.StartOrGetAsync(41, StartIdempotencyKey.Create(group), token)).GetHandleOrThrow();
        var localDefinition = reader.GetRequiredService<IWorkflowDefinitionRegistry>().Register(workflow).GetHandleOrThrow();
        var local = await localDefinition.GetInstanceAsync(remote.InstanceId, token);
        Assert.IsType<WorkflowOutputResult<int>.Pending>(await local.GetOutputAsync(token));

        var steady = new List<Stage>();
        var waiting = new List<Task<int>>(waiters);
        try
        {
            var armed = clock.WhenNextArmed(waiters);
            var before = reads.Take();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < waiters; i++)
                waiting.Add(local.WaitForOutputAsync(token).AsTask());
            var all = Task.WhenAll(waiting);
            var firstResult = Task.WhenAny(waiting);
            await AwaitRearmAsync(armed, firstResult, token);
            var initial = Stage.Complete(before, reads.Take(), start, 0);
            AssertStage(initial, waiters, 0);
            Assert.Equal(waiters, clock.Armed);
            Assert.Equal(0, clock.Fired);

            // The first controlled tick warms the recheck branch. Each following tick starts
            // only after all pending callers have read and armed their next one-shot timer.
            async Task<Stage> TickPendingAsync()
            {
                var next = clock.WhenNextArmed(waiters);
                var prior = reads.Take();
                var begun = Stopwatch.GetTimestamp();
                var dispatchMs = clock.Advance(waiters);
                await AwaitRearmAsync(next, firstResult, token);
                var stage = Stage.Complete(prior, reads.Take(), begun, dispatchMs);
                AssertStage(stage, waiters, 0);
                return stage;
            }
            var warmup = await TickPendingAsync();
            for (var tick = 0; tick < SteadyTicks; tick++)
                steady.Add(await TickPendingAsync());

            before = reads.Take();
            var message = WorkflowInboundEvent.Create(contract, EventId.Create("approved-" + group), correlation,
                null, TimeProvider.System.GetUtcNow(), new WorkflowEventRoute.Direct(remote.InstanceId));
            var commitStart = Stopwatch.GetTimestamp();
            var accepted = await writer.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token);
            var writerAcceptMs = Stopwatch.GetElapsedTime(commitStart).TotalMilliseconds;
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(accepted);
            Assert.Equal(42, Assert.IsType<WorkflowOutputResult<int>.Available>(await remote.GetOutputAsync(token)).Output);
            Assert.Equal(before, reads.Take());
            Assert.All(waiting, task => Assert.False(task.IsCompleted));
            var armedBeforeTerminal = clock.Armed;
            start = Stopwatch.GetTimestamp();
            var terminalDispatchMs = clock.Advance(waiters);
            var results = await all.WaitAsync(token);
            var terminal = Stage.Complete(before, reads.Take(), start, terminalDispatchMs);
            AssertStage(terminal, waiters, waiters);
            Assert.All(results, result => Assert.Equal(42, result));
            Assert.Equal(armedBeforeTerminal, clock.Armed);

            var row = new
            {
                provider, waiters, poolSize = ReaderPoolSize, initial, warmup, steady, writerAcceptMs, terminal,
                observerTimerArms = clock.Armed, observerTimerFirings = clock.Fired
            };
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            await File.AppendAllTextAsync(outputFile, JsonSerializer.Serialize(row, options) + Environment.NewLine, token);
        }
        finally
        {
            await timeout.CancelAsync();
            // Dispose provider connections only after every public waiter has unwound.
            try { await Task.WhenAll(waiting); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private static async Task AwaitRearmAsync(Task armed, Task<Task<int>> firstResult, CancellationToken token)
    {
        // Surface e.g. a provider read failure immediately instead of awaiting its missing re-arm.
        var completed = await Task.WhenAny(armed, firstResult).WaitAsync(token);
        if (completed != armed)
        {
            await (await firstResult);
            throw new InvalidOperationException("A pending workflow returned before the remote completion.");
        }
        await armed;
    }

    private static void AssertStage(Stage stage, int projections, int checkpoints)
    {
        Assert.Equal(projections, stage.ProjectionReads);
        Assert.Equal(checkpoints, stage.CheckpointReads);
    }

    private sealed record Stage(double ElapsedMs, double DispatchMs, int ProjectionReads, int CheckpointReads)
    {
        internal static Stage Complete((int Projections, int Checkpoints) before, (int Projections, int Checkpoints) after,
            long start, double dispatchMs) => new(Stopwatch.GetElapsedTime(start).TotalMilliseconds, dispatchMs,
                after.Projections - before.Projections, after.Checkpoints - before.Checkpoints);
    }

    private static ServiceProvider BuildHost(IServiceCollection services)
    {
        services.AddLogging();
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions
                { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions
                { PartitionId = ResourceGovernancePartitionId.Create("workflow-cost"), Pools = [] }
        });
        // No background pump. Start and event acceptance still go through the public durable facade.
        return services.BuildServiceProvider();
    }

    private static void Decorate<T>(IServiceCollection services, Func<T, T> decorate) where T : class
    {
        var descriptor = services.Single(d => d.ServiceType == typeof(T));
        var factory = descriptor.ImplementationFactory ?? throw new InvalidOperationException($"Expected a factory for {typeof(T)}.");
        services.Remove(descriptor);
        services.AddSingleton(sp => decorate((T)factory(sp)));
    }

    private sealed class ReadCounts
    {
        internal int Projections;
        internal int Checkpoints;
        internal (int Projections, int Checkpoints) Take() =>
            (Volatile.Read(ref Projections), Volatile.Read(ref Checkpoints));
    }

    private sealed class CountingProjections(IWorkflowProjectionStore inner, ReadCounts reads) : IWorkflowProjectionStore
    {
        public async Task<Option<WorkflowProjectionSnapshot>> GetAsync(InstanceId id, CancellationToken token)
        {
            var result = await inner.GetAsync(id, token);
            Interlocked.Increment(ref reads.Projections);
            return result;
        }
        public Task ApplyAsync(IReadOnlyList<ProjectionWrite> writes, CancellationToken token) => inner.ApplyAsync(writes, token);
        public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(DefinitionId? definition, EventName name,
            CorrelationId correlation, CancellationToken token) => inner.FindActiveWaitsAsync(definition, name, correlation, token);
        public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(CancellationToken token) =>
            inner.ListLeaseRecoveryCandidatesAsync(token);
    }

    private sealed class RecheckClock : TimeProvider
    {
        private readonly Clock clock = new(DateTimeOffset.UtcNow);
        private TaskCompletionSource? next;
        private int armTarget;
        private int armed;
        private int fired;
        internal int Armed => Volatile.Read(ref armed);
        internal int Fired => Volatile.Read(ref fired);
        public override DateTimeOffset GetUtcNow() => clock.Now;
        public override long GetTimestamp() => clock.TimeProvider.GetTimestamp();
        public override long TimestampFrequency => clock.TimeProvider.TimestampFrequency;

        internal Task WhenNextArmed(int count)
        {
            var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref next, notification);
            Volatile.Write(ref armTarget, checked(Armed + count));
            return notification.Task;
        }

        internal double Advance(int expected)
        {
            var before = Fired;
            var start = Stopwatch.GetTimestamp();
            clock.Advance(Recheck);
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.Equal(expected, Fired - before);
            return ms;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Recheck || period != Timeout.InfiniteTimeSpan)
                return clock.TimeProvider.CreateTimer(callback, state, dueTime, period);
            var timer = clock.TimeProvider.CreateTimer(arg =>
            {
                Interlocked.Increment(ref fired);
                callback(arg);
            }, state, dueTime, period);
            if (Interlocked.Increment(ref armed) == Volatile.Read(ref armTarget))
                Volatile.Read(ref next)?.TrySetResult();
            return timer;
        }
    }
}
