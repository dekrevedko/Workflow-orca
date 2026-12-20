using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using FsCheck.Fluent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Building;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Providers.InMemory;
using OrcaCore.Verification;

if (args is ["--schedule"]) return Election.Explore();
using var lean = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]), "--runtime")
{
    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
})!;
try
{
    if (!args.Contains("--negative-control"))
    {
        foreach (int shape in Enumerable.Range(0, 3))
        foreach (int ticks in new[] { -1, 0, 1 })
        foreach (bool failure in new[] { false, true })
        foreach (int limit in new[] { 1, 2 })
        foreach (bool cancel in new[] { false, true })
        {
            var t = new Trial(shape, ticks, failure, limit, cancel);
            if (await PolicyChecks.CompareAsync(t, false, lean) is { } mismatch)
            {
                Console.Error.WriteLine($"{t}: {mismatch}");
                return 1;
            }
        }
        Console.WriteLine("72 structured deadline cases matched Lean");
    }
    var cases = Arb.From(
        from shape in Gen.Choose(0, 2)
        from ticks in Gen.Elements(-1, 0, 1)
        from failure in Gen.Elements(false, true)
        from retry in Gen.Choose(1, 2)
        from cancel in Gen.Elements(false, false, true)
        select new Trial(shape, ticks, failure, retry, cancel),
        t => t.Shape > 0 ? [t with { Shape = 0 }] : Array.Empty<Trial>());
    return TraceRunner.Run(args[1..], "structured policy", cases,
        (trial, control) => PolicyChecks.CompareAsync(trial, control, lean),
        "Control counts a late result as successful", 120);
}
finally
{
    lean.StandardInput.Close();
    await lean.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    if (lean.ExitCode != 0) throw new InvalidDataException("Lean oracle failed");
}

internal sealed record Trial(int Shape, int Ticks, bool Failure, int Limit, bool Cancel);

internal static class PolicyChecks
{
    private sealed class ValueState
    {
        public int Lane { get; init; } = 1;
        public int Value { get; set; }
    }

    // Timers deliberately never notify. The driver must check its absolute
    // deadline when the business result arrives, even for a delayed callback.
    private sealed class Clock(Trial trial) : TimeProvider
    {
        private long ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref ticks));
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
            => new SilentTimer();
        internal void Advance() => Interlocked.Add(ref ticks, TimeSpan.TicksPerSecond + trial.Ticks);
        internal readonly ConcurrentQueue<(int Lane, int Attempt, string Operation)> Calls = new();
        internal readonly TaskCompletionSource<InstanceId> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class SilentTimer : ITimer
    {
        public bool Change(TimeSpan due, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Body(Trial trial, Clock clock) : IStep<ValueState>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<ValueState> context, CancellationToken token)
        {
            var run = context.Execution;
            var state = context.State;
            clock.Calls.Enqueue((state.Lane, run.AttemptNumber, run.OperationId.ToString()));
            if (state.Value != 0) throw new InvalidDataException("Uncommitted state leaked into retry");
            if (state.Lane == 1 && run.AttemptNumber == 1)
            {
                state.Value = 999;
                clock.Advance();
                if (trial.Cancel)
                {
                    clock.Entered.SetResult(run.WorkflowInstanceId);
                    await clock.Release.Task.WaitAsync(token);
                }
                if (trial.Failure) return new StepResult.Failed(new WorkflowLifecycleException("injected"));
            }
            state.Value = state.Lane;
            return new StepResult.Completed();
        }
    }

    internal static async Task<string?> CompareAsync(Trial trial, bool control, Process lean)
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = watchdog.Token;
        var clock = new Clock(trial);
        // Provider commit checks and the driver must observe the same deadline boundary.
        using var services = new ServiceCollection().AddSingleton(clock).AddSingleton<TimeProvider>(clock)
            .AddSingleton(trial).AddTransient<Body>()
            .AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var events = services.GetRequiredService<IWorkflowEventStore>();
        var projections = services.GetRequiredService<IWorkflowProjectionStore>();
        var processor = new DurableCommandProcessor(events);
        var registry = new DurableDefinitionRegistry(2, services, new Dictionary<Type, int> { [typeof(Body)] = 2 });
        var runtime = new DurableWorkflowRuntime(processor, registry, clock, projectionStore: projections);
        var root = Workflow.Durable<ValueState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(_ => new ValueState());
        var timeout = TimeSpan.FromSeconds(1);
        var definition = trial.Shape switch
        {
            0 => root.Then<Body>().WithStepTimeout(timeout).WithRetry(trial.Limit).End().Build(),
            1 => root.Parallel<int>(branches =>
            {
                branches.Branch(AuthoredBranchId.Create("first"), _ => new ValueState(),
                    b => b.Then<Body>().WithStepTimeout(timeout).WithRetry(trial.Limit).Return(v => v.Value.Value));
                branches.Branch(AuthoredBranchId.Create("second"), _ => new ValueState { Lane = 2 },
                    b => b.Then<Body>().Return(v => v.Value.Value));
            }).WhenAll((_, values) => new ValueState { Value = values.Sum(v => v.Result) }).End().Build(),
            _ => root.ForEach<int, ValueState, int>(_ => [1, 2], ForEachOptions.Create(2, 1),
                i => new ValueState { Lane = i.Item },
                b => b.Then<Body>().WithStepTimeout(timeout).WithRetry(trial.Limit).Return(v => v.Value.Value))
                .WhenAll((_, values) => new ValueState { Value = values.Sum(v => v.Result) }).End().Build()
        };
        runtime.RegisterDefinition(definition);
        var run = runtime.StartOrGetAsync<int, ValueState>("policy", definition.DefinitionId, DefinitionVersion.Initial, 0, token);
        if (trial.Cancel)
        {
            try
            {
                if (await Task.WhenAny(run, clock.Entered.Task).WaitAsync(token) == run)
                    throw new InvalidDataException($"Missed active lane for {(await run).InstanceId}");
                await processor.ProcessAsync(new CancelWorkflowCommand
                {
                    CommandId = CommandId.New(), InstanceId = await clock.Entered.Task, RequestedAt = clock.GetUtcNow()
                }, token);
            }
            finally { clock.Release.TrySetResult(); }
        }
        var id = (await run.WaitAsync(token)).InstanceId;
        var stream = new WorkflowStreamId(id);
        var history = await events.LoadTailAsync(stream, StreamVersion.Empty, token);
        for (int i = 0; i < 16 && !history.OfType<WorkflowTerminalEvent>().Any(); i++)
        {
            await runtime.DriveAsync(id, token);
            history = await events.LoadTailAsync(stream, StreamVersion.Empty, token);
        }
        var status = history.OfType<WorkflowTerminalEvent>().Single().Status;
        var checkpoint = (await events.LoadCheckpointAsync(id, token)).Value;
        var saved = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var value = JsonSerializer.Deserialize<ValueState>(saved.StatePayload)!.Value;
        var calls = clock.Calls.Where(c => c.Lane == 1).ToArray();
        if (!calls.Select(c => c.Attempt).SequenceEqual(Enumerable.Range(1, calls.Length)) ||
            calls.Select(c => c.Operation).Distinct().Count() != 1) return "retry identity changed";
        int width = trial.Shape == 0 ? 1 : 2;
        var terminal = status switch
        {
            WorkflowInstanceStatus.Completed => 0, WorkflowInstanceStatus.Failed => 1,
            WorkflowInstanceStatus.Cancelled => 2, _ => -1
        };
        if (terminal == 0 && clock.Calls.Select(c => c.Operation).Distinct().Count() != width)
            return "wrong successful visit count";
        int ticks = control && trial.Ticks >= 0 ? -1 : trial.Ticks;
        int[] request = [27, width, ticks, trial.Failure ? 1 : 0, trial.Limit, trial.Cancel ? 1 : 0];
        await lean.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        var expected = JsonSerializer.Deserialize<int[]>((await lean.StandardOutput.ReadLineAsync(token))!)!;
        int[] observed = [terminal, calls.Length, value];
        if (!observed.SequenceEqual(expected))
            return $"deadline outcome mismatch {string.Join(',', expected)} vs {string.Join(',', observed)}";
        var before = clock.Calls.Count;
        await runtime.DriveAsync(id, token);
        if (before != clock.Calls.Count || (await events.LoadTailAsync(stream, checkpoint.StreamVersion, token)).Count != 0)
            return "terminal redispatch changed state";
        return null;
    }
}
