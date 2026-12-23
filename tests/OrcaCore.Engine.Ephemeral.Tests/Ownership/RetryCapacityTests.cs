using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.Engine.Ephemeral.Governance;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Ownership;

public sealed class RetryCapacityTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Attempt = TimeSpan.FromSeconds(1);
    private static readonly TransientPoolName Pool = TransientPoolName.Create("e02-capacity");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static IEnumerable<object[]> OverlapCases()
    {
        foreach (var shape in new[] { "root", "branch", "item" })
        foreach (var delayed in new[] { false, true })
        foreach (var throws in new[] { false, true })
        foreach (var beforeWinner in new[] { false, true }) yield return [shape, delayed, throws, beforeWinner];
    }

    [Theory]
    [MemberData(nameof(OverlapCases))]
    public async Task FreeRetry_PreservesCoordinateInputAndWinnerAcrossLatePhysicalReturn(
        string shape, bool delayed, bool throws, bool beforeWinner)
    {
        await using var host = new Host("none", throws: throws);
        var start = host.Start(shape, 2, delayed);
        await host.Probe.FirstEntered.Task.WaitAsync(Guard, Token);
        host.Clock.Advance(Attempt);
        await host.AdvanceBackoff(start, delayed);
        await host.Probe.SecondEntered.Task.WaitAsync(Guard, Token);
        AssertCoordinate(host.Probe.VictimCalls(), 2);
        if (beforeWinner)
        {
            host.Probe.ReleaseOld.TrySetResult();
            await host.FirstPhysicalBoundary.Task.WaitAsync(Guard, Token);
            Assert.Equal(17, host.PublishedState().Value);
            if (shape == "root") Assert.Equal(17, host.LiveRootState().Value);
        }
        host.Probe.ReleaseSecond.TrySetResult();
        var handle = (await start.WaitAsync(Guard, Token)).GetHandleOrThrow();
        Assert.Equal(22, await handle.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
        var selected = await handle.GetSnapshotAsync(Token);
        if (!beforeWinner) Assert.False(handle.WaitForSettlementAsync(Token).IsCompleted);
        host.Probe.ReleaseOld.TrySetResult();
        await handle.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(22, (await handle.GetStateAsync<State>(Token)).Value);
        Assert.Equal(22, await handle.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
        Assert.Equal(selected.Status, (await handle.GetSnapshotAsync(Token)).Status);
        AssertCoordinate(host.Probe.VictimCalls(), 2);
    }

    public static IEnumerable<object[]> GovernedCases()
    {
        foreach (var capacity in new[] { "pool", "throttle", "ordinary" })
        foreach (var delayed in new[] { false, true })
        foreach (var throws in new[] { false, true }) yield return [capacity, delayed, throws];
    }

    [Theory]
    [MemberData(nameof(GovernedCases))]
    public async Task GovernedRetry_CannotEnterUntilOldLifetimeWrappedTaskSettles(string capacity, bool delayed, bool throws)
    {
        await using var host = new Host(capacity, throws: throws, holdPhysical: true);
        var start = host.Start("root", 2, delayed);
        await host.Probe.FirstEntered.Task.WaitAsync(Guard, Token);
        host.Clock.Advance(Attempt);
        await host.AdvanceBackoff(start, delayed);
        await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Single(host.Probe.VictimCalls());
        Assert.False(host.Probe.SecondEntered.Task.IsCompleted);
        host.Probe.ReleaseOld.TrySetResult();
        await host.FirstPhysicalBoundary.Task.WaitAsync(Guard, Token);
        Assert.False(host.Probe.SecondEntered.Task.IsCompleted);
        Assert.Equal(17, host.PublishedState().Value);
        Assert.Equal(17, host.LiveRootState().Value);
        host.ReleasePhysical.TrySetResult();
        await host.Probe.SecondEntered.Task.WaitAsync(Guard, Token);
        AssertCoordinate(host.Probe.VictimCalls(), 2);
        host.Probe.ReleaseSecond.TrySetResult();
        var handle = (await start.WaitAsync(Guard, Token)).GetHandleOrThrow();
        Assert.Equal(22, await handle.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
        await handle.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(22, (await handle.GetStateAsync<State>(Token)).Value);
    }

    [Theory]
    [InlineData("pool", false)]
    [InlineData("pool", true)]
    [InlineData("throttle", false)]
    [InlineData("throttle", true)]
    public async Task CancelledRetry_DoesNotStealRivalCapacityAfterOldReturn(string capacity, bool wrapperHeld)
    {
        await using var host = new Host(capacity, holdPhysical: wrapperHeld);
        var start = host.Start("root", 2, false);
        await host.Probe.FirstEntered.Task.WaitAsync(Guard, Token);
        host.Clock.Advance(Attempt);
        await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
        var victim = (await start.WaitAsync(Guard, Token)).GetHandleOrThrow();
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await victim.RequestCancellationAsync(Token));
        var cancelled = await Unavailable(victim);
        Assert.Equal(WorkflowInstanceStatus.Cancelled, cancelled.Status);
        var rivalStart = host.Start("root", 1, false, "rival");
        await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.False(host.Probe.RivalEntered.Task.IsCompleted);
        host.Probe.ReleaseOld.TrySetResult();
        await host.FirstPhysicalBoundary.Task.WaitAsync(Guard, Token);
        if (wrapperHeld) Assert.False(host.Probe.RivalEntered.Task.IsCompleted);
        host.ReleasePhysical.TrySetResult();
        await host.Probe.RivalEntered.Task.WaitAsync(Guard, Token);
        Assert.Single(host.Probe.VictimCalls());
        Assert.NotEqual(host.Probe.VictimCalls()[0].Operation, host.Probe.Calls.Single(c => c.Role == "rival").Operation);
        await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.False(host.Probe.ReleaseRival.Task.IsCompleted);
        Assert.Equal(17, (await victim.GetStateAsync<State>(Token)).Value);
        host.Probe.ReleaseRival.TrySetResult();
        var rival = (await rivalStart.WaitAsync(Guard, Token)).GetHandleOrThrow();
        Assert.Equal(33, await rival.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await victim.GetSnapshotAsync(Token)).Status);
    }

    [Theory]
    [InlineData("callback")]
    [InlineData("release-wrapper")]
    public async Task CapacityReleaseAndCallback_AreIndependentFinalSettlementOwners(string lastOwner)
    {
        var physicalBoundary = Signal();
        var allowPhysical = Signal();
        var releaseBoundary = Signal();
        var allowRelease = Signal();
        var bodyEntered = Signal();
        var allowBody = Signal();
        var callbackEntered = Signal();
        using var allowCallback = new ManualResetEventSlim();
        using var parent = new CancellationTokenSource();
        using var retention = new EphemeralRetentionCoordinator(TimeProvider.System, null);
        var lifetime = new EphemeralInstanceLifetime(InstanceId.Parse(Guid.NewGuid().ToString()));
        lifetime.Initialize(() => { }, (_, kind) =>
        {
            if (kind == EphemeralWorkKind.PhysicalAttempt) { physicalBoundary.TrySetResult(); return new ValueTask(allowPhysical.Task); }
            if (kind == EphemeralWorkKind.CapacityRelease) { releaseBoundary.TrySetResult(); return new ValueTask(allowRelease.Task); }
            return ValueTask.CompletedTask;
        }, retention);
        Assert.True(lifetime.TryAccept(Token));
        using var cancellation = lifetime.CreateCancellationScope(parent.Token);
        var coordinator = new ResourceGovernanceCoordinator(Options("pool"));
        Assert.True(coordinator.TryEnterStep(typeof(RetryStep), Pool.Value, out var oldLease));
        GovernanceLease? rival = null;
        var physical = lifetime.RunAsync(EphemeralWorkKind.PhysicalAttempt, () => cancellation.RunAsync(async () =>
        {
            var registration = cancellation.Token.Register(() =>
            {
                callbackEntered.TrySetResult();
                Assert.True(allowCallback.Wait(Guard));
            });
            bodyEntered.TrySetResult();
            await allowBody.Task;
            registration.Unregister();
            return 99;
        }));
        Task cancel = Task.CompletedTask;
        Task release = Task.CompletedTask;
        try
        {
            await bodyEntered.Task.WaitAsync(Guard, Token);
            cancel = cancellation.CancelAsync();
            release = lifetime.RunAsync(EphemeralWorkKind.CapacityRelease, () => oldLease.RetainUntil(physical));
            await callbackEntered.Task.WaitAsync(Guard, Token);
            lifetime.SignalTerminal();
            allowBody.TrySetResult();
            await physicalBoundary.Task.WaitAsync(Guard, Token);
            Assert.Equal(1, Assert.Single(coordinator.Snapshot()).ActiveSlots);
            Assert.False(coordinator.TryEnterStep(typeof(RetryStep), Pool.Value, out _));
            allowPhysical.TrySetResult();
            await physical.WaitAsync(Guard, Token);
            await releaseBoundary.Task.WaitAsync(Guard, Token);
            Assert.Equal(0, Assert.Single(coordinator.Snapshot()).ActiveSlots);
            Assert.True(coordinator.TryEnterStep(typeof(RetryStep), Pool.Value, out rival));
            if (lastOwner == "callback")
            {
                allowRelease.TrySetResult();
                await release.WaitAsync(Guard, Token);
                Assert.False(lifetime.FinalSettlement.IsCompleted);
                allowCallback.Set();
                await cancel.WaitAsync(Guard, Token);
            }
            else
            {
                allowCallback.Set();
                await cancel.WaitAsync(Guard, Token);
                Assert.False(lifetime.FinalSettlement.IsCompleted);
                allowRelease.TrySetResult();
                await release.WaitAsync(Guard, Token);
            }
            await lifetime.FinalSettlement.WaitAsync(Guard, Token);
            Assert.Equal(1, Assert.Single(coordinator.Snapshot()).ActiveSlots);
            await oldLease.DisposeAsync();
            Assert.Equal(1, Assert.Single(coordinator.Snapshot()).ActiveSlots);
        }
        finally
        {
            allowCallback.Set(); allowBody.TrySetResult(); allowPhysical.TrySetResult(); allowRelease.TrySetResult();
            await Task.WhenAll(physical, cancel, release).WaitAsync(Guard, CancellationToken.None);
            if (rival is not null) await rival.DisposeAsync();
        }
        Assert.Equal(0, Assert.Single(coordinator.Snapshot()).ActiveSlots);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("pool", false)]
    [InlineData("pool", true)]
    [InlineData("throttle", false)]
    [InlineData("throttle", true)]
    public async Task PublicCancellationOfQueuedRetry_PreventsAnotherPhysicalAdmission(string capacity, bool delayed)
    {
        await using var host = new Host(capacity, firstOutcome: capacity == "none" ? "returned" : "timeout");
        var start = host.Start("root", 2, delayed);
        await host.Probe.FirstEntered.Task.WaitAsync(Guard, Token);
        if (capacity != "none") host.Clock.Advance(Attempt);
        var handle = (await start.WaitAsync(Guard, Token)).GetHandleOrThrow();
        if (capacity != "none")
        {
            if (delayed) host.Clock.Advance(TimeSpan.FromSeconds(5));
            await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
        }
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await handle.RequestCancellationAsync(Token));
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await Unavailable(handle)).Status);
        host.Clock.Advance(TimeSpan.FromDays(1));
        host.Probe.ReleaseOld.TrySetResult();
        await handle.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Single(host.Probe.VictimCalls());
        Assert.False(host.Probe.SecondEntered.Task.IsCompleted);
        Assert.Equal(17, (await handle.GetStateAsync<State>(Token)).Value);
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await handle.GetSnapshotAsync(Token)).Status);
    }

    public static IEnumerable<object[]> BudgetCases()
    {
        foreach (var budget in new[] { 1, 2 })
        foreach (var outcome in new[] { "returned", "thrown", "timeout" })
        foreach (var delayed in new[] { false, true }) yield return [budget, outcome, delayed];
        foreach (var outcome in new[] { "excluded", "success" })
        foreach (var delayed in new[] { false, true }) yield return [2, outcome, delayed];
    }

    [Theory]
    [MemberData(nameof(BudgetCases))]
    public async Task RetryBudgetAndEligibility_ChangeOnlyAtAnEligibleLogicalFailure(int budget, string outcome, bool delayed)
    {
        await using var host = new Host("none", firstOutcome: outcome);
        host.Probe.ReleaseSecond.TrySetResult();
        var start = host.Start("root", budget, delayed);
        await host.Probe.FirstEntered.Task.WaitAsync(Guard, Token);
        if (outcome == "timeout") host.Clock.Advance(Attempt);
        var shouldRetry = budget == 2 && outcome is "returned" or "thrown" or "timeout";
        if (shouldRetry) await host.AdvanceBackoff(start, delayed);
        var handle = (await start.WaitAsync(Guard, Token)).GetHandleOrThrow();
        if (shouldRetry || outcome == "success")
            Assert.Equal(shouldRetry ? 22 : 11, await handle.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
        else
        {
            var error = await Unavailable(handle);
            Assert.Equal(outcome == "timeout" ? "WF-STEP-TIMEOUT" : host.Probe.Error.Code, error.Failure!.Code);
            if (outcome == "timeout") Assert.Null(error.InnerException);
            else Assert.Same(host.Probe.Error, error.InnerException);
        }
        AssertCoordinate(host.Probe.VictimCalls(), shouldRetry ? 2 : 1);
        host.Clock.Advance(TimeSpan.FromDays(1));
        host.Probe.ReleaseOld.TrySetResult();
        await handle.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        AssertCoordinate(host.Probe.VictimCalls(), shouldRetry ? 2 : 1);
        Assert.Equal(shouldRetry ? 22 : outcome == "success" ? 11 : 17, (await handle.GetStateAsync<State>(Token)).Value);
    }

    [Theory]
    [InlineData("pool")]
    [InlineData("throttle")]
    public async Task ExactTransferredLease_ReleasesOnceAndNeverDebitsItsSuccessor(string capacity)
    {
        var coordinator = new ResourceGovernanceCoordinator(Options(capacity));
        Assert.True(coordinator.TryEnterStep(typeof(RetryStep), Pool.Value, out var old));
        var physical = Signal();
        var release = old.RetainUntil(physical.Task);
        GovernanceLease? successor = null;
        try
        {
            await old.DisposeAsync(); await old.DisposeAsync();
            Assert.Equal(1, Assert.Single(coordinator.Snapshot()).ActiveSlots);
            Assert.False(coordinator.TryEnterStep(typeof(RetryStep), Pool.Value, out _));
            physical.TrySetResult();
            await release.WaitAsync(Guard, Token);
            Assert.Equal(0, Assert.Single(coordinator.Snapshot()).ActiveSlots);
            Assert.True(coordinator.TryEnterStep(typeof(RetryStep), Pool.Value, out successor));
            await old.DisposeAsync(); await old.DisposeAsync();
            Assert.Equal(1, Assert.Single(coordinator.Snapshot()).ActiveSlots);
            Assert.False(coordinator.TryEnterStep(typeof(RetryStep), Pool.Value, out _));
        }
        finally
        {
            physical.TrySetResult();
            await release.WaitAsync(Guard, CancellationToken.None);
            if (successor is not null) await successor.DisposeAsync();
            await old.DisposeAsync();
        }
        Assert.Equal(0, Assert.Single(coordinator.Snapshot()).ActiveSlots);
    }

    [Theory]
    [Trait("AC", "AC-649")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancellationPreservesFinalFailureAndWithdrawsPendingRetry(int budget)
    {
        await using var host = new Host("none", firstOutcome: "returned");
        var victim = (await host.Start("root", budget, true).WaitAsync(Guard, Token)).GetHandleOrThrow();
        var request = await victim.RequestCancellationAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(budget == 1 ? WorkflowCancellationRequestStatus.AlreadyTerminal
            : WorkflowCancellationRequestStatus.Requested, request);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var unavailable = await Unavailable(victim);
        Assert.Equal(budget == 1 ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.Cancelled, unavailable.Status);
        if (budget == 1) Assert.Equal(host.Probe.Error.Code, unavailable.Failure!.Code);
        await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Single(host.Probe.VictimCalls());
        Assert.Equal(17, (await victim.GetStateAsync<State>(Token)).Value);
    }

    [Fact]
    [Trait("AC", "AC-653")]
    public async Task CapacityWaitDoesNotSpendTheRetryBudget()
    {
        await using var host = new Host("pool", firstOutcome: "failure");
        using var registry = new EphemeralWorkflowDefinitionRegistry(host.Engine);
        var definition = registry.Register(Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State(17, role)).Then<RetryStep>()
            .WithRetry(2, Attempt).WithStepTimeout(Attempt * 3).WithTransientPool(Pool)
            .End(s => s.Value.Value).Build()).GetHandleOrThrow();
        var holder = registry.Register(Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(role => new State(17, role)).Then<RetryStep>().WithTransientPool(Pool)
            .End(s => s.Value.Value).Build()).GetHandleOrThrow();

        host.Clock.Advance(Attempt * 4);
        var victim = (await definition.StartOrGetAsync("victim", StartIdempotencyKey.Create("retry"), Token)).GetHandleOrThrow();
        Assert.Single(host.Probe.VictimCalls());
        var rival = holder.StartOrGetAsync("rival", StartIdempotencyKey.Create("holder"), Token).AsTask();
        await host.Probe.RivalEntered.Task.WaitAsync(Guard, Token);
        host.Clock.Advance(Attempt); // eligible at 5
        await host.FailedGrant.Reader.ReadAsync(Token).AsTask().WaitAsync(Guard, Token);
        host.Clock.Advance(Attempt * 15);
        Assert.Single(host.Probe.VictimCalls());
        host.Probe.ReleaseRival.TrySetResult();
        await host.Probe.SecondEntered.Task.WaitAsync(Guard, Token); // admitted at 20
        AssertCoordinate(host.Probe.VictimCalls(), 2);
        Assert.Equal(33, await (await rival.WaitAsync(Guard, Token)).GetHandleOrThrow().WaitForOutputAsync(Token));
        var output = victim.WaitForOutputAsync(Token).AsTask();
        host.Clock.Advance(Attempt * 2);
        Assert.False(output.IsCompleted);
        host.Clock.Advance(Attempt);
        var unavailable = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => output.WaitAsync(Guard, Token));
        Assert.Equal("WF-STEP-TIMEOUT", unavailable.Failure!.Code);
        Assert.False(victim.WaitForSettlementAsync(Token).IsCompleted);
        host.Probe.ReleaseSecond.TrySetResult();
        await victim.WaitForSettlementAsync(Token).AsTask().WaitAsync(Guard, Token);
        Assert.Equal(17, (await victim.GetStateAsync<State>(Token)).Value);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<WorkflowOutputUnavailableException> Unavailable(WorkflowInstanceHandle<int> handle) =>
        await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => handle.WaitForOutputAsync(Token).AsTask().WaitAsync(Guard, Token));
    private static void AssertCoordinate(Invocation[] calls, int count)
    {
        Assert.Equal(count, calls.Length);
        Assert.All(calls, call => Assert.Equal(17, call.Input));
        Assert.All(calls, call => Assert.Equal(calls[0].Operation, call.Operation));
        Assert.All(calls, call => Assert.Equal(calls[0].Instance, call.Instance));
        Assert.Equal(Enumerable.Range(1, count), calls.Select(call => call.Ordinal));
    }
    private static EphemeralWorkflowEngineOptions Options(string capacity) => new()
    {
        ExecutionResources = capacity == "ordinary"
            ? Hosting.ExecutionResourceCatalog.Create(b => b.For(ExecutionResourceName.Create("db")).OnThisHost().MaxConcurrent(1))
            : Hosting.ExecutionResourceCatalog.Empty,
        StepThrottles = capacity == "throttle" ? new Dictionary<Type, int> { [typeof(RetryStep)] = 1 } : new Dictionary<Type, int>(),
        TransientPools = capacity == "pool" ? new Dictionary<string, int> { [Pool.Value] = 1 } : new Dictionary<string, int>()
    };

    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        private readonly string capacity;
        private int physicalCompletions;
        private readonly List<Task<WorkflowStartResult<WorkflowInstanceHandle<int>>>> starts = [];
        internal FakeTimeProvider Clock { get; } = new();
        internal Probe Probe { get; }
        internal EphemeralWorkflowEngine Engine { get; }
        internal Channel<bool> FailedGrant { get; } = Channel.CreateUnbounded<bool>();
        internal TaskCompletionSource FirstPhysicalBoundary { get; } = Signal();
        internal TaskCompletionSource ReleasePhysical { get; } = Signal();
        internal Host(string capacity, string firstOutcome = "timeout", bool throws = false, bool holdPhysical = false)
        {
            this.capacity = capacity;
            Probe = new Probe(firstOutcome, throws);
            services = new ServiceCollection().AddSingleton(new RetryStep(Probe)).BuildServiceProvider();
            Engine = new EphemeralWorkflowEngine(Clock, Options(capacity) with
            {
                GovernanceWaitStarting = () => FailedGrant.Writer.TryWrite(true),
                WorkCompletionPending = (_, kind) =>
                {
                    if (kind != EphemeralWorkKind.PhysicalAttempt || Interlocked.Increment(ref physicalCompletions) != 1) return ValueTask.CompletedTask;
                    FirstPhysicalBoundary.TrySetResult();
                    return holdPhysical ? new ValueTask(ReleasePhysical.Task) : ValueTask.CompletedTask;
                }
            }, services);
        }
        internal Task<WorkflowStartResult<WorkflowInstanceHandle<int>>> Start(string shape, int budget, bool delayed, string role = "victim")
        {
            var backoff = delayed ? TimeSpan.FromSeconds(5) : TimeSpan.Zero;
            var root = Workflow.Ephemeral<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(value => new State(17, value));
            EphemeralWorkflowDefinition<string, int> definition;
            if (shape == "root")
            {
                var body = root.Then<RetryStep>().WithRetry(budget, backoff).WithStepTimeout(Attempt);
                if (capacity == "pool") body = body.WithTransientPool(Pool);
                if (capacity == "ordinary") body.UsingResource(ExecutionResourceName.Create("db"));
                definition = body.End(s => s.Value.Value).Build();
            }
            else if (shape == "branch")
            {
                definition = root.Parallel<int>(branches => branches.Branch<State>(AuthoredBranchId.Create("retry"), p => p.Value, body =>
                {
                    var step = body.Then<RetryStep>().WithRetry(budget, backoff).WithStepTimeout(Attempt);
                    if (capacity == "pool") step = step.WithTransientPool(Pool);
                    step.Return(s => s.Value.Value);
                })).WhenAll((parent, results) => new State(results.Single().Result, parent.Value.Role)).End(s => s.Value.Value).Build();
            }
            else
            {
                definition = root.ForEach<int, State, int>(_ => [17], ForEachOptions.Create(1), item => new State(item.Item, role), body =>
                {
                    var step = body.Then<RetryStep>().WithRetry(budget, backoff).WithStepTimeout(Attempt);
                    if (capacity == "pool") step = step.WithTransientPool(Pool);
                    step.Return(s => s.Value.Value);
                }).WhenAll((parent, results) => new State(results.Single().Result, parent.Value.Role)).End(s => s.Value.Value).Build();
            }
            var task = new EphemeralWorkflowDefinitionRegistry(Engine).Register(definition).GetHandleOrThrow()
                .StartOrGetAsync(role, StartIdempotencyKey.Create(Guid.NewGuid().ToString()), Token).AsTask();
            starts.Add(task);
            return task;
        }
        internal async Task AdvanceBackoff(Task<WorkflowStartResult<WorkflowInstanceHandle<int>>> start, bool delayed)
        {
            if (!delayed) return;
            _ = (await start.WaitAsync(Guard, Token)).GetHandleOrThrow();
            Clock.Advance(TimeSpan.FromSeconds(5));
        }
        internal State PublishedState()
        {
            Assert.True(Engine.TryGetFacadeInstance(Probe.VictimCalls()[0].Instance, out var runtime));
            return (State)runtime!.CopyState();
        }
        internal State LiveRootState()
        {
            Assert.True(Engine.TryGetFacadeInstance(Probe.VictimCalls()[0].Instance, out var runtime));
            return (State)runtime!.StateObject;
        }
        public async ValueTask DisposeAsync()
        {
            Probe.ReleaseOld.TrySetResult(); Probe.ReleaseSecond.TrySetResult(); Probe.ReleaseRival.TrySetResult(); ReleasePhysical.TrySetResult();
            foreach (var id in Probe.Calls.Select(c => c.Instance).Distinct())
            {
                if (Engine.TryGetFacadeInstance(id, out _)) await Engine.RequestTerminationAsync(id, CancellationToken.None).WaitAsync(Guard);
            }
            foreach (var start in starts)
            {
                try
                {
                    var result = await start.WaitAsync(Guard);
                    await result.GetHandleOrThrow().WaitForSettlementAsync(CancellationToken.None).AsTask().WaitAsync(Guard);
                }
                catch (OperationCanceledException)
                {
                    // Cleanup termination can cancel an in-flight start after a primary assertion failed.
                }
            }
            Engine.Dispose(); services.Dispose();
        }
    }

    private sealed class Probe(string firstOutcome, bool throws)
    {
        internal ConcurrentQueue<Invocation> Calls { get; } = new();
        internal TaskCompletionSource FirstEntered { get; } = Signal();
        internal TaskCompletionSource SecondEntered { get; } = Signal();
        internal TaskCompletionSource RivalEntered { get; } = Signal();
        internal TaskCompletionSource ReleaseOld { get; } = Signal();
        internal TaskCompletionSource ReleaseSecond { get; } = Signal();
        internal TaskCompletionSource ReleaseRival { get; } = Signal();
        internal OrcaCoreException Error { get; } = new RetryError(firstOutcome == "excluded");
        internal Invocation[] VictimCalls() => Calls.Where(c => c.Role == "victim").ToArray();
        internal async ValueTask<StepResult> Execute(StepContext<State> context)
        {
            Calls.Enqueue(new Invocation(context.Execution.WorkflowInstanceId, context.Execution.OperationId, context.Execution.AttemptNumber, context.State.Value, context.State.Role));
            if (context.State.Role == "rival")
            {
                RivalEntered.TrySetResult(); await ReleaseRival.Task;
                context.ReplaceState(new State(33, "rival")); return new StepResult.Completed();
            }
            if (context.Execution.AttemptNumber > 1)
            {
                SecondEntered.TrySetResult(); await ReleaseSecond.Task;
                context.ReplaceState(new State(22, "victim")); return new StepResult.Completed();
            }
            context.State.Value = 71; // Detect missing pre-invocation detachment, not only replacement fencing.
            FirstEntered.TrySetResult();
            if (firstOutcome == "timeout")
            {
                await ReleaseOld.Task;
                context.ReplaceState(new State(99, "victim"));
                if (throws) throw new IOException("late first attempt");
                return new StepResult.Completed();
            }
            context.ReplaceState(new State(firstOutcome == "success" ? 11 : 99, "victim"));
            return firstOutcome switch { "thrown" => throw Error, "success" => new StepResult.Completed(), _ => new StepResult.Failed(Error) };
        }
    }
    private sealed class RetryStep(Probe probe) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken) => probe.Execute(context);
    }
    private sealed class RetryError(bool excluded) : OrcaCoreException(excluded ? "SFE-TYPE-E02" : "APP-E02-FAILED", "selected first failure");
    private sealed record Invocation(InstanceId Instance, StepOperationId Operation, int Ordinal, int Input, string Role);
    public sealed class State(int value, string role)
    {
        public int Value { get; set; } = value;
        public string Role { get; init; } = role;
    }
}
