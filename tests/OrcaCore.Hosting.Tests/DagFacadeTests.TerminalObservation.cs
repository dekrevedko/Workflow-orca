using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting.Dag;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DagFacadeTests
{
    [Theory]
    [InlineData("before")]
    [InlineData("during")]
    [InlineData("after")]
    public async Task TerminalWait_ReturnsAuthoritativeSnapshotAcrossRegistrationCuts(string cut)
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        await using var fixture = await StartTerminalObservationAsync(token);
        var attempts = 0;
        fixture.Probe.BeforeSubscription = async (_, innerToken) =>
        {
            Interlocked.Increment(ref attempts);
            if (cut != "before") return;
            fixture.Probe.Entered.TrySetResult();
            await fixture.Probe.Release.Task.WaitAsync(innerToken);
        };
        if (cut == "during") fixture.Probe.HoldNextSubscription(fixture.Watch.RunId.Value);
        var waiting = fixture.Watch.WaitForTerminalAsync(fixture.WaitToken).AsTask();
        if (cut != "after")
        {
            await fixture.Probe.Entered.Task.WaitAsync(token);
            fixture.Reads.Should().Be(1, "the initial read has completed and the recheck has not run");
            var committed = await fixture.CompleteOwnerAsync(token);
            waiting.IsCompleted.Should().BeFalse();
            fixture.Probe.Release.TrySetResult();
            (await waiting).Should().BeEquivalentTo(committed, options => options.WithStrictOrdering());
            fixture.Reads.Should().Be(2);
            Volatile.Read(ref attempts).Should().Be(1);
            if (cut == "before")
            {
                var alreadyTerminal = await fixture.Watch.WaitForTerminalAsync(fixture.WaitToken);
                alreadyTerminal.Should().BeEquivalentTo(committed, options => options.WithStrictOrdering());
                fixture.Reads.Should().Be(3);
                Volatile.Read(ref attempts).Should().Be(1, "an initially terminal run needs no subscription");
            }
            return;
        }

        var delay = await fixture.Clock.NextTimerAsync(token);
        fixture.Reads.Should().Be(2, "the first wait reads once before and once after subscribing");
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(fixture.WaitToken);
        var departing = fixture.Watch.WaitForTerminalAsync(stopped.Token).AsTask();
        var beforeRun = await fixture.Run.GetSnapshotAsync(token);
        var beforeChild = await fixture.ReadChildAsync(beforeRun, token);
        beforeChild.Status.Should().Be(WorkflowInstanceStatus.Running);
        await stopped.CancelAsync();
        (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => departing)).CancellationToken.Should().Be(stopped.Token);
        (await fixture.Run.GetSnapshotAsync(token)).Should().BeEquivalentTo(beforeRun, options => options.WithStrictOrdering());
        (await fixture.ReadChildAsync(beforeRun, token)).Should().BeEquivalentTo(beforeChild);
        waiting.IsCompleted.Should().BeFalse();
        fixture.Reads.Should().Be(3);

        for (var i = 0; i < 3; i++)
        {
            fixture.Clock.Advance(delay);
            delay = await fixture.Clock.NextTimerAsync(token);
            fixture.Reads.Should().Be(3, "a successful renewal must not read the run");
        }
        Volatile.Read(ref attempts).Should().Be(4, "one subscription and three renewals");
        var authoritative = await fixture.CompleteOwnerAsync(token);
        waiting.IsCompleted.Should().BeFalse("the observer host has not processed the addressed ready record");
        (await fixture.ProcessAddressedNoticesAsync(token)).Should().BeGreaterThan(0);
        (await waiting).Should().BeEquivalentTo(authoritative, options => options.WithStrictOrdering());
        fixture.Reads.Should().Be(4, "one read after the accepted notice serves the surviving waiter");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedObserverOperation_UsesOneSharedReadForPendingPublicWaiters(bool renewal)
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        await using var fixture = await StartTerminalObservationAsync(token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var deniedAttempt = renewal ? 2 : 1;
        fixture.Probe.BeforeSubscription = async (_, innerToken) =>
        {
            if (Interlocked.Increment(ref attempts) != deniedAttempt) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(innerToken);
        };
        fixture.Probe.OverrideSubscription = subscription => Volatile.Read(ref attempts) == deniedAttempt
            ? new(DagRunSubscribeOutcomeV1.CapacityExceeded, subscription.AfterVersion)
            : null;
        try
        {
            var waiters = Enumerable.Range(0, 4).Select(_ => fixture.Watch.WaitForTerminalAsync(fixture.WaitToken).AsTask()).ToArray();
            if (renewal) fixture.Clock.Advance(await fixture.Clock.NextTimerAsync(token));
            await entered.Task.WaitAsync(token);
            var expected = waiters.Length + (renewal ? 1 : 0);
            fixture.Reads.Should().Be(expected);
            waiters.Should().OnlyContain(waiter => !waiter.IsCompleted);
            release.TrySetResult();
            foreach (var waiter in waiters)
                await Assert.ThrowsAsync<DagObserverCapacityException>(() => waiter);
            fixture.Reads.Should().Be(expected + 1, "the denied operation needs one authoritative read for all current waiters");
            Volatile.Read(ref attempts).Should().Be(deniedAttempt);
            (await fixture.Run.GetSnapshotAsync(token)).Status.Should().Be(DagRunStatus.Running);
        }
        finally { release.TrySetResult(); }
    }

    private static async Task<TerminalObservationFixture> StartTerminalObservationAsync(CancellationToken token)
    {
        var gate = new TerminalObservationGate();
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Then<TerminalObservationGate>().End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create("gated"), child.Reference).MapInput(input => input.RunInput);
        var plan = graph.Build();
        var owner = CreateHost(1, services => services.AddSingleton(gate), child);
        var store = owner.Services.GetRequiredService<IWorkflowEventStore>();
        var clock = new TerminalObserverClock();
        var probe = new DagEventStoreProbe();
        var reads = 0;
        var observer = CreateHost(1, services =>
        {
            services.AddSingleton(store.GetType(), store);
            services.AddSingleton<TimeProvider>(clock);
            Decorate(services, probe);
        }, child);
        try
        {
            await owner.StartAsync(token);
            var ownerDefinition = owner.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
            var run = (await ownerDefinition.StartOrGetAsync(7, StartIdempotencyKey.Create("observer-cut"), token)).GetHandleOrThrow();
            await gate.Entered.Task.WaitAsync(token);
            var observerDefinition = observer.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
            var watch = await observerDefinition.GetRunAsync(run.RunId, token);
            probe.RewriteCheckpoint = checkpoint =>
            {
                Interlocked.Increment(ref reads);
                return checkpoint;
            };
            var services = observer.Services;
            // The cold observer has no discovery reads. Keep the ready pump's notice
            // validation on the underlying store so the count measures only the wait.
            var pump = new DurableDagReadyPump(store, services.GetRequiredService<IWorkflowOutboxStore>(),
                services.GetRequiredService<DurableDagHostIdentity>(), services.GetRequiredService<IDurableDagReadySinkV1>(),
                services.GetRequiredService<DurableDagNotifications>());
            return new(owner, observer, run, watch, gate, clock, probe, () => Volatile.Read(ref reads), pump,
                CancellationTokenSource.CreateLinkedTokenSource(token));
        }
        catch
        {
            gate.Release.TrySetResult();
            observer.Dispose();
            await StopAsync(owner);
            throw;
        }
    }

    private sealed record TerminalObservationFixture(IHost Owner, IHost Observer, DagRunHandle Run, DagRunHandle Watch,
        TerminalObservationGate Gate, TerminalObserverClock Clock, DagEventStoreProbe Probe, Func<int> CountReads,
        DurableDagReadyPump ReadyPump, CancellationTokenSource WaitStop) : IAsyncDisposable
    {
        internal int Reads => CountReads();
        internal CancellationToken WaitToken => WaitStop.Token;

        internal async Task<DagRunSnapshot> CompleteOwnerAsync(CancellationToken token)
        {
            Gate.Release.TrySetResult();
            var committed = await Run.WaitForTerminalAsync(token);
            committed.Status.Should().Be(DagRunStatus.Succeeded);
            return await Run.GetSnapshotAsync(token);
        }

        internal async Task<WorkflowProjectionSnapshot> ReadChildAsync(DagRunSnapshot run, CancellationToken token) =>
            (await Owner.Services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(run.Nodes.Single().ChildInstanceId!, token)).Value;

        internal Task<int> ProcessAddressedNoticesAsync(CancellationToken token) =>
            ReadyPump.PumpOnceAsync(new(32, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30)), token);

        public async ValueTask DisposeAsync()
        {
            Probe.Release.TrySetResult();
            await WaitStop.CancelAsync();
            WaitStop.Dispose();
            Gate.Release.TrySetResult();
            Observer.Dispose();
            await StopAsync(Owner);
        }
    }

    private sealed class TerminalObservationGate : IStep<int>
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new StepResult.Completed();
        }
    }

    private sealed class TerminalObserverClock : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();
        private readonly Channel<TimeSpan> timers = Channel.CreateUnbounded<TimeSpan>();

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = clock.CreateTimer(callback, state, dueTime, period);
            timers.Writer.TryWrite(dueTime);
            return timer;
        }

        internal ValueTask<TimeSpan> NextTimerAsync(CancellationToken token) => timers.Reader.ReadAsync(token);
        internal void Advance(TimeSpan duration) => clock.Advance(duration);
    }
}
