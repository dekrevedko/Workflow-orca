using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting;

namespace OrcaCore.Benchmarks.Scenarios;

[MemoryDiagnoser]
public class EphemeralTimerBenchmarks
{
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(1);
    private ServiceProvider services = null!;
    private CallbackClock clock = null!;
    private WorkflowInstanceHandle<int> handle = null!;

    [IterationSetup]
    public void Setup() => SetupAsync().GetAwaiter().GetResult();

    private async Task SetupAsync()
    {
        var workflow = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Delay(Delay).End(s => s.Value + 1).Build();
        var collection = new ServiceCollection();
        clock = new CallbackClock();
        collection.AddSingleton<TimeProvider>(clock);
        collection.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            TransientPools = []
        }).AddWorkflow(workflow);
        services = collection.BuildServiceProvider();
        var definition = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(workflow.Reference);
        handle = (await definition.StartOrGetAsync(41, StartIdempotencyKey.Create("timer"))).GetHandleOrThrow();
        clock.SelectDelay();
    }

    [Benchmark(Baseline = true)]
    public Task<int> OnTime() => FinishAsync(Delay);

    [Benchmark]
    public Task<int> EarlyAndRearmed()
    {
        var remaining = TimeSpan.FromMilliseconds(1);
        clock.AdvanceAndFire(Delay - remaining);
        if (clock.Remaining != remaining)
            throw new InvalidOperationException("Early one-shot callback was not rearmed.");
        return FinishAsync(remaining);
    }

    private async Task<int> FinishAsync(TimeSpan advance)
    {
        clock.AdvanceAndFire(advance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await handle.WaitForOutputAsync(timeout.Token);
        await handle.WaitForSettlementAsync(timeout.Token);
        return result == 42 ? result : throw new InvalidOperationException("Wrong timer result.");
    }

    [IterationCleanup]
    public void Cleanup() => CleanupAsync().GetAwaiter().GetResult();

    private async Task CleanupAsync() => await services.DisposeAsync();

    // Only the workflow's one-shot timer is driven. No wall-clock sleep enters the measurement.
    private sealed class CallbackClock : TimeProvider
    {
        private readonly List<OneShot> timers = [];
        private OneShot selected = null!;
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public TimeSpan Remaining => selected.Due;
        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new OneShot(callback, state);
            timer.Change(dueTime, period);
            timers.Add(timer);
            return timer;
        }

        internal void SelectDelay() => selected = timers.Single(t => t.Due == Delay);

        internal void AdvanceAndFire(TimeSpan elapsed)
        {
            now += elapsed;
            selected.Fire();
        }

        private sealed class OneShot(TimerCallback callback, object? state) : ITimer
        {
            public TimeSpan Due { get; private set; } = Timeout.InfiniteTimeSpan;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime;
                return true;
            }

            public void Fire()
            {
                if (Due < TimeSpan.Zero) throw new InvalidOperationException("Timer is not armed.");
                Due = Timeout.InfiniteTimeSpan;
                callback(state);
            }

            public void Dispose() => Due = Timeout.InfiniteTimeSpan;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
