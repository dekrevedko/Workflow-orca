using Microsoft.Extensions.Time.Testing;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Ownership;

public sealed class InstanceControlTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);
    private static TimeSpan Seconds(int seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public async Task Issue109_ThrowingReturnSettlesOnlyItsItem()
    {
        using var engine = new EphemeralWorkflowEngine(new FakeTimeProvider());
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        var seen = new List<int>();
        var definition = registry.Register(Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v => v).ForEach<int, int, int>(_ => [1, 2, 3], ForEachOptions.Create(3, 1), i => i.Item,
                b => b.Then(ctx => { seen.Add(ctx.State); return ValueTask.CompletedTask; })
                    .Return(s => s.Value == 2 ? throw new InvalidOperationException("invalid settlement") : s.Value))
            .WhenAllOutcomes((_, rows) =>
            {
                var failed = Assert.Single(rows.OfType<ForEachItemOutcome<int>.Failed>());
                Assert.Equal(1, failed.Index);
                Assert.Equal("WF-STEP-UNHANDLED", failed.Failure.Code);
                Assert.Contains("invalid settlement", failed.Failure.Message);
                return rows.Count;
            }).End(s => s.Value).Build()).GetHandleOrThrow();
        var handle = (await definition.StartOrGetAsync(0, StartIdempotencyKey.Create("items"), Token)).GetHandleOrThrow();
        Assert.Equal(3, await handle.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
        Assert.Equal(new[] { 1, 2, 3 }, seen);
    }

    [Fact]
    [Trait("AC", "AC-647")]
    [Trait("AC", "AC-506")]
    public async Task WorkArrivingDuringEvictionBelongsToTheSuccessor()
    {
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        using var allowRetirement = new ManualResetEventSlim();
        var retiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var lane = new InstanceExecutionLane(onLaneEvicted: _ =>
        {
            if (Interlocked.Increment(ref count) != 1) return;
            retiring.TrySetResult();
            if (allowRetirement.Wait(Guard, Token)) retired.TrySetResult();
        });
        await lane.RunAsync(id, _ => Task.CompletedTask, Token).WaitAsync(Guard, Token);
        await retiring.Task.WaitAsync(Guard, Token);
        var busy = lane.RunAsync(id, _ =>
        {
            successor.TrySetResult();
            return release.Task;
        }, Token);
        try
        {
            await successor.Task.WaitAsync(Guard, Token);
            var arrivals = Enumerable.Range(1, 128)
                .Select(i => lane.RunAsync(id, _ => Task.FromResult(i), Token)).ToArray();
            allowRetirement.Set();
            await retired.Task.WaitAsync(Guard, Token);
            Assert.Equal(1, lane.ActiveLaneCount);
            Assert.All(arrivals, wake => Assert.False(wake.IsCompleted));
            release.TrySetResult();
            Assert.Equal(Enumerable.Range(1, 128), await Task.WhenAll(arrivals).WaitAsync(Guard, Token));
        }
        finally
        {
            allowRetirement.Set();
            release.TrySetResult();
            await busy.WaitAsync(Guard, Token);
        }
    }

    [Theory]
    [Trait("AC", "AC-647")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaturatedOrdinaryQueueAllowsKeyReplayAndIndependentProgress(bool terminate)
    {
        var clock = new FakeTimeProvider();
        var lane = new InstanceExecutionLane();
        using var engine = new EphemeralWorkflowEngine(clock, new InMemoryInstanceRegistry(), lane);
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        var drained = 0;
        var definition = registry.Register(Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v => v).Delay(Seconds(1)).Then(context =>
            {
                Interlocked.Increment(ref entries);
                entered.TrySetResult();
                if (!release.Wait(Seconds(15), Token)) throw new TimeoutException();
                context.ReplaceState(19);
                return ValueTask.CompletedTask;
            }).End(s => s.Value).Build()).GetHandleOrThrow();
        var other = registry.Register(Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v => v).End(s => s.Value).Build()).GetHandleOrThrow();
        var key = StartIdempotencyKey.Create("contended");
        var handle = (await definition.StartOrGetAsync(17, key, Token)).GetHandleOrThrow();
        var settlement = handle.WaitForSettlementAsync(Token).AsTask();
        Task[] submissions = [];
        try
        {
            clock.Advance(Seconds(1));
            await entered.Task.WaitAsync(Guard, Token);
            submissions = Enumerable.Range(0, 1025).Select(_ => lane.RunAsync(handle.InstanceId, token =>
            {
                Interlocked.Increment(ref drained);
                return Task.CompletedTask;
            }, Token)).ToArray();
            var replay = await definition.StartOrGetAsync(17, key, Token).AsTask().WaitAsync(Guard, Token);
            Assert.Equal(handle.InstanceId, replay.GetHandleOrThrow().InstanceId);
            var unrelated = await other.StartOrGetAsync(22, StartIdempotencyKey.Create("free"), Token)
                .AsTask().WaitAsync(Guard, Token);
            Assert.Equal(22, await unrelated.GetHandleOrThrow().WaitForOutputAsync(Token));

            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var observer = handle.WaitForOutputAsync(caller.Token).AsTask();
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => observer.WaitAsync(Guard, Token));
            Assert.Equal(0, Volatile.Read(ref drained));
            Assert.Equal(1, Volatile.Read(ref entries));
            if (terminate)
            {
                Assert.Equal(WorkflowCancellationRequestStatus.Requested,
                    await handle.RequestCancellationAsync(Token).AsTask().WaitAsync(Guard, Token));
                Assert.Equal(WorkflowTerminationStatus.Terminated,
                    await handle.TerminateAsync(Token).AsTask().WaitAsync(Guard, Token));
                Assert.False(settlement.IsCompleted);
            }
        }
        finally
        {
            release.Set();
            await Task.WhenAll(submissions).WaitAsync(Guard, Token);
            await settlement.WaitAsync(Guard, Token);
        }
        Assert.Equal(1025, drained);
        Assert.Equal(1, entries);
        Assert.Equal(terminate ? 17 : 19, await handle.GetStateAsync<int>(Token));
        if (!terminate) Assert.Equal(19, await handle.WaitForOutputAsync(Token));
    }

    [Theory]
    [Trait("AC", "AC-649")]
    [InlineData("terminate")]
    [InlineData("deadline")]
    [InlineData("stop")]
    public async Task ControlFencesABlockedOutputSelector(string action)
    {
        var clock = new FakeTimeProvider();
        using var engine = new EphemeralWorkflowEngine(clock);
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var definition = registry.Register(Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v => v).CompleteWithin(Seconds(6)).Delay(Seconds(1)).End(s =>
            {
                entered.TrySetResult();
                if (!release.Wait(Seconds(15), Token)) throw new TimeoutException();
                return s.Value;
            }).Build()).GetHandleOrThrow();
        var handle = (await definition.StartOrGetAsync(17, StartIdempotencyKey.Create("output"), Token)).GetHandleOrThrow();
        var settlement = handle.WaitForSettlementAsync(Token).AsTask();
        var output = handle.WaitForOutputAsync(Token).AsTask();
        var final = action == "terminate" ? WorkflowInstanceStatus.Terminated : WorkflowInstanceStatus.TimedOut;
        try
        {
            clock.Advance(Seconds(1));
            await entered.Task.WaitAsync(Guard, Token);
            if (action == "terminate")
                Assert.Equal(WorkflowTerminationStatus.Terminated, await handle.TerminateAsync(Token).AsTask().WaitAsync(Guard, Token));
            else
            {
                if (action == "stop")
                    Assert.IsType<EphemeralHostShutdownResult.Incomplete>(await engine.HostLifetime.StopAsync(TimeSpan.Zero, Token));
                clock.Advance(Seconds(5));
            }
            var unavailable = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => output.WaitAsync(Guard, Token));
            Assert.Equal(final, unavailable.Status);
            Assert.False(settlement.IsCompleted);
        }
        finally
        {
            release.Set();
            await settlement.WaitAsync(Guard, Token);
        }
        if (action != "stop")
            Assert.Equal(final, (await handle.GetSnapshotAsync(Token)).Status);
        else
            Assert.IsType<EphemeralHostShutdownResult.Completed>(
                await engine.HostLifetime.StopAsync(Timeout.InfiniteTimeSpan, Token).AsTask().WaitAsync(Guard, Token));
    }

    [Theory]
    [Trait("AC", "AC-649")]
    [InlineData("cancel")]
    [InlineData("stop")]
    [InlineData("terminate")]
    public async Task BlockedBodyCannotDelayControlOrFakeSettlement(string action)
    {
        var clock = new FakeTimeProvider();
        using var engine = new EphemeralWorkflowEngine(clock);
        using var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entries = 0;
        async ValueTask Body(StepContext<int> context)
        {
            Interlocked.Increment(ref entries);
            entered.TrySetResult();
            await release.Task;
            context.ReplaceState(99);
        }
        var builder = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Delay(Seconds(1));
        var body = action == "terminate" ? builder.Then(Body)
            : builder.CompleteWithin(Seconds(6)).Then(Body).WithStepTimeout(Seconds(4)).WithRetry(2);
        var definition = registry.Register(body.End(s => s.Value).Build()).GetHandleOrThrow();
        var handle = (await definition.StartOrGetAsync(17, StartIdempotencyKey.Create("blocked"), Token)).GetHandleOrThrow();
        var output = handle.WaitForOutputAsync(Token).AsTask();
        var settlement = handle.WaitForSettlementAsync(Token).AsTask();
        try
        {
            clock.Advance(Seconds(1));
            await entered.Task.WaitAsync(Guard, Token);
            clock.Advance(Seconds(3));
            if (action == "terminate")
                Assert.Equal(WorkflowTerminationStatus.Terminated, await handle.TerminateAsync(Token).AsTask().WaitAsync(Guard, Token));
            else
            {
                if (action == "cancel")
                {
                    Assert.Equal(WorkflowCancellationRequestStatus.Requested, await handle.RequestCancellationAsync(Token).AsTask().WaitAsync(Guard, Token));
                    Assert.Equal(WorkflowCancellationRequestStatus.AlreadyRequested, await handle.RequestCancellationAsync(Token));
                }
                else
                    Assert.IsType<EphemeralHostShutdownResult.Incomplete>(await engine.HostLifetime.StopAsync(TimeSpan.Zero, Token));

                clock.Advance(Seconds(1));
                if (action == "cancel")
                    Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await handle.GetSnapshotAsync(Token)).Status);
                Assert.False(output.IsCompleted);
                clock.Advance(Seconds(1));
            }
            var unavailable = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => output.WaitAsync(Guard, Token));
            Assert.Equal(action == "terminate" ? WorkflowInstanceStatus.Terminated : WorkflowInstanceStatus.TimedOut, unavailable.Status);
            Assert.False(settlement.IsCompleted);
            Assert.Equal(1, entries);
            if (action != "stop")
                Assert.Equal(17, await handle.GetStateAsync<int>(Token));
        }
        finally
        {
            release.TrySetResult();
            await settlement.WaitAsync(Guard, Token);
            Assert.IsType<EphemeralHostShutdownResult.Completed>(
                await engine.HostLifetime.StopAsync(Timeout.InfiniteTimeSpan, Token).AsTask().WaitAsync(Guard, Token));
        }
    }
}
