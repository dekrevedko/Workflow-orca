using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ContinuationRefillTests
{
    [Fact]
    [Trait("AC", "AC-677")]
    public async Task CompletedVisitRefillsOnlyItsSlotWhileSiblingRemainsBlocked()
    {
        await using var host = new ContinuationHost(2);
        await host.AdmitAsync(1);
        await host.AdmitAsync(2);
        await host.StartAsync();
        var step = host.Step;
        var first = await step.NextAsync(host.Token);
        var second = await step.NextAsync(host.Token);
        Assert.Equal([1, 2], new[] { first, second }.Order());
        Assert.Equal(2, host.Claims.Active.Count);
        Assert.Equal(0, host.Pump.AvailableWorkers);
        await host.AdmitAsync(3);
        step.Release(second);
        // No delivery tick, recovery scan or release of the first key.
        Assert.Equal(3, await step.NextAsync(host.Token));
        Assert.Equal(2, host.Claims.Active.Count);
        Assert.Equal(0, host.Pump.AvailableWorkers);
        Assert.Equal(2, host.Claims.Limits.First());
        Assert.All(host.Claims.Limits.Skip(1), count => Assert.Equal(1, count));
        step.ReleaseAll();
        await host.StopAsync();
        Assert.Empty(host.Claims.Active);
        Assert.Equal(2, host.Pump.AvailableWorkers);
        Assert.Equal([1, 2, 3], step.Entries.Order());
    }

    [Fact]
    [Trait("AC", "AC-677")]
    public async Task PartialBatchReleasesUnusedReservationBeforeTheNextPoll()
    {
        await using var host = new ContinuationHost(2);
        await host.AdmitAsync(1);
        await host.StartAsync();
        Assert.Equal(1, await host.Step.NextAsync(host.Token));
        // The admitted worker can race the reserving thread's finally.
        while (host.Pump.AvailableWorkers == 0)
        {
            host.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.Single(host.Claims.Active);
        Assert.Equal(2, Assert.Single(host.Claims.Limits));
        await host.AdmitAsync(2);
        await host.SweepAsync();
        Assert.Equal(2, await host.Step.NextAsync(host.Token));
        Assert.Equal([2, 1], host.Claims.Limits);
        Assert.Equal(0, host.Pump.AvailableWorkers);
        Assert.Equal(2, host.Claims.Active.Count);
        host.Step.ReleaseAll();
        await host.StopAsync();
        Assert.Equal(2, host.Pump.AvailableWorkers);
        Assert.Empty(host.Claims.Active);
    }

    [Fact]
    [Trait("AC", "AC-677")]
    public async Task OneSlotDoesNotPrefetchAndRotatesFromOrdinaryToDueRecoveryAndBack()
    {
        await using var host = new ContinuationHost(1);
        var (_, held) = await host.ExpireAsync(3);
        await host.AdmitAsync(1);
        await host.AdmitAsync(2);
        await host.StartAsync();
        var step = host.Step;
        Assert.Equal(1, await step.NextAsync(host.Token));
        Assert.Single(host.Claims.Active);
        Assert.Equal(1, Assert.Single(host.Claims.Limits));
        Assert.Equal(0, host.Pump.AvailableWorkers);
        host.Clock.Inner.Advance(TimeSpan.FromSeconds(5));
        await host.SweepAsync();
        await host.SweepAsync();
        Assert.Single(host.Claims.Limits);
        step.Release(1);
        Assert.Equal(3, await step.NextAsync(host.Token));
        Assert.Empty(host.Claims.Active);
        Assert.Equal(0, host.Pump.AvailableWorkers);
        Assert.Equal(OutboxRecordState.Claimed, (await host.Outbox.GetStateAsync(held.OutboxRecordId, host.Token)).Value);
        step.Release(3);
        Assert.Equal(2, await step.NextAsync(host.Token));
        Assert.Single(host.Claims.Active);
        step.Release(2);
        await host.StopAsync();
        Assert.Empty(host.Claims.Active);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.All(host.Claims.Limits, count => Assert.Equal(1, count));
        Assert.Equal([1, 3, 2], step.Entries);
        Assert.True(await host.Outbox.ReleaseAsync(held.OutboxRecordId, held.DispatchAttempt, host.Token));
    }

    [Fact]
    [Trait("AC", "AC-677")]
    public async Task ShutdownDeadlineBoundsReleaseWhenClaimReturnsAfterStop()
    {
        using var stopping = new CancellationTokenSource();
        await using var host = new ContinuationHost(1, new ApplicationLifetime(stopping));
        var token = host.Token;
        var gate = host.Claims.Gate = new ContinuationHost.ClaimGate();
        await host.AdmitAsync(1);
        await host.StartAsync();
        try
        {
            await host.Claims.Acquired.Task.WaitAsync(token);
            var original = Assert.Single(host.Claims.Deliveries);
            // Synchronously close admission before returning the outstanding claim.
            stopping.Cancel();
            var stop = host.StopAsync();
            await host.Clock.Draining.Task.WaitAsync(token);
            gate.ReturnClaim.SetResult();
            await gate.Releasing.Task.WaitAsync(token);
            Assert.False(stop.IsCompleted);
            Assert.Equal(0, host.Pump.AvailableWorkers);
            host.Clock.Inner.Advance(TimeSpan.FromSeconds(25));
            Assert.False(stop.IsCompleted);
            host.Clock.Inner.Advance(TimeSpan.FromSeconds(4));
            await stop.WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.Equal(0, host.Pump.AvailableWorkers);
            // A successor reclaims the expired delivery before the old release completes.
            // Fair selection may offer another continuation for this instance first.
            host.Clock.Inner.Advance(TimeSpan.FromMinutes(5));
            var seen = new HashSet<OutboxRecordId>();
            var successor = Assert.Single(await host.Outbox.ClaimAsync(host.Request(), token));
            while (successor.OutboxRecordId != original.OutboxRecordId)
            {
                Assert.True(seen.Add(successor.OutboxRecordId));
                Assert.True(await host.Outbox.ReleaseAsync(successor.OutboxRecordId, successor.DispatchAttempt, token));
                successor = Assert.Single(await host.Outbox.ClaimAsync(host.Request(), token));
            }
            Assert.Equal(original.DispatchAttempt + 1, successor.DispatchAttempt);
            gate.AllowRelease.SetResult();
            Assert.False(await gate.Applied.Task.WaitAsync(token));
            while (host.Pump.AvailableWorkers == 0)
            {
                token.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            Assert.Equal(1, host.Pump.AvailableWorkers);
            Assert.Single(host.Claims.Limits);
            Assert.Empty(host.Step.Entries);
            Assert.True(await host.Outbox.ReleaseAsync(successor.OutboxRecordId, successor.DispatchAttempt, token));
        }
        finally
        {
            gate.ReturnClaim.TrySetResult();
            gate.AllowRelease.TrySetResult();
        }
    }

    [Fact]
    [Trait("AC", "AC-677")]
    public async Task BlockingCancellationCallbackDoesNotOwnTheShutdownTimer()
    {
        await using var host = new ContinuationHost(1);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Step.OnCancellation = () =>
        {
            entered.TrySetResult();
            release.Wait(host.Token);
            returned.TrySetResult();
            throw new InvalidOperationException("Injected cancellation callback failure.");
        };
        await host.AdmitAsync(1);
        await host.StartAsync();
        Assert.Equal(1, await host.Step.NextAsync(host.Token));
        var stop = host.StopAsync();
        try
        {
            await host.Clock.Draining.Task.WaitAsync(host.Token);
            var tick = Task.Run(() => host.Clock.Inner.Advance(TimeSpan.FromSeconds(25)), host.Token);
            await entered.Task.WaitAsync(host.Token);
            await tick.WaitAsync(TimeSpan.FromSeconds(5), host.Token);
            host.Clock.Inner.Advance(TimeSpan.FromSeconds(4));
            await stop.WaitAsync(TimeSpan.FromSeconds(5), host.Token);
            Assert.False(returned.Task.IsCompleted);
        }
        finally
        {
            release.Set();
            host.Step.Release(1);
        }
        await returned.Task.WaitAsync(host.Token);
        await host.Pump.DrainPhysicalAsync(host.Token);
        Assert.Single(host.Step.Entries);
        Assert.Equal(1, host.Pump.AvailableWorkers);
    }

    private sealed class ApplicationLifetime(CancellationTokenSource stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
    }

    [Fact]
    [Trait("AC", "AC-677")]
    public async Task FailedClaimReleasesCapacityAndWaitsForBackoffBeforeRetry()
    {
        await using var host = new ContinuationHost(1);
        host.Claims.FailFirst = true;
        await host.AdmitAsync(1);
        await host.StartAsync();
        await host.Clock.BackingOff.Task.WaitAsync(host.Token);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        host.Clock.Delivery.Advance(TimeSpan.FromSeconds(5));
        Assert.Single(host.Claims.Limits);
        Assert.Empty(host.Step.Entries);
        host.Clock.Inner.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await host.Step.NextAsync(host.Token));
        Assert.Equal([1, 1], host.Claims.Limits);
        host.Step.Release(1);
        await host.StopAsync();
        Assert.Empty(host.Claims.Active);
        Assert.Equal(1, host.Pump.AvailableWorkers);
        Assert.Single(host.Step.Entries);
    }
}

// Start only the continuation service. The test controls delivery, expiry and physical
// returns independently, with the actual in-memory claim selector and instance authority.
internal sealed class ContinuationHost : IAsyncDisposable
{
    private readonly ServiceProvider services;
    private readonly DurableWorkflowRuntime seed;
    private readonly DurableWorkflowDefinition<int> definition;
    private readonly IHostedService worker;
    private readonly CancellationTokenSource guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    private readonly Channel<bool> sweeps = Channel.CreateUnbounded<bool>();
    private Task? stop;
    internal readonly HostClock Clock = new();
    internal readonly GatedStep Step = new();
    internal readonly ClaimProbe Claims;
    internal readonly DurableContinuationPump Pump;
    internal readonly IWorkflowEventStore Store;
    internal readonly IWorkflowOutboxStore Outbox;
    internal CancellationToken Token => guard.Token;

    internal ContinuationHost(int slots, IHostApplicationLifetime? lifetime = null,
        ContinuationGroupingOptions? grouping = null, bool advertise = false)
    {
        guard.CancelAfter(TimeSpan.FromSeconds(20));
        definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).Then<GatedStep>().End().Build();
        var registrations = new ServiceCollection();
        registrations.AddSingleton<TimeProvider>(Clock);
        if (lifetime is not null) registrations.AddSingleton(lifetime);
        registrations.AddSingleton(Step);
        registrations.AddOrcaCoreInMemoryDurableProvider();
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("drain"), Pools = [] }
        }).AddWorkflow(definition);
        registrations.AddSingleton<ClaimProbe>(sp => advertise
            ? new GroupedProbe(sp.GetRequiredService<IWorkflowOutboxStore>())
            : new ClaimProbe(sp.GetRequiredService<IWorkflowOutboxStore>()));
        registrations.AddSingleton(sp => new DurableContinuationPump(
            sp.GetRequiredService<ClaimProbe>(), sp.GetRequiredService<DurableWorkflowRuntime>(),
            sp.GetRequiredService<DurableCommandProcessor>(), Clock, maxDegreeOfParallelism: slots, grouping: grouping));
        registrations.AddSingleton(sp => new DurableInboxContinuationPump(
            new SweepProbe(sp.GetRequiredService<IWorkflowInboxStore>(), sweeps.Writer),
            sp.GetRequiredService<IWorkflowProjectionStore>(), sp.GetRequiredService<DurableWorkflowRuntime>(), Clock));
        services = registrations.BuildServiceProvider();
        Store = services.GetRequiredService<IWorkflowEventStore>();
        Outbox = services.GetRequiredService<IWorkflowOutboxStore>();
        EventStoreCertificationTests.SetClaimClock(Outbox, Clock.GetUtcNow);
        seed = new DurableWorkflowRuntime(services.GetRequiredService<DurableCommandProcessor>(),
            services.GetRequiredService<DurableDefinitionRegistry>(), Clock, new DurableDriverBudget(1, TimeSpan.FromSeconds(30)));
        Claims = services.GetRequiredService<ClaimProbe>();
        Pump = services.GetRequiredService<DurableContinuationPump>();
        worker = Assert.Single(services.GetServices<IHostedService>(),
            s => s.GetType().Name == "OrcaCoreContinuationPumpHostedService");
    }

    internal async Task<InstanceId> AdmitAsync(int value) => (await seed.StartOrGetAsync<int, int>(
        $"work-{value}", definition.DefinitionId, definition.DefinitionVersion, value, Token)).InstanceId;

    internal OutboxClaimRequest Request() => new(100, Clock.GetUtcNow(), TimeSpan.FromMinutes(5))
        { Capabilities = seed.Capabilities, KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };

    internal async Task<(InstanceId Id, OutboxWrite Held)> ExpireAsync(int value)
    {
        var id = await AdmitAsync(value);
        var held = Assert.Single(await Outbox.ClaimAsync(Request(), Token));
        Assert.Equal(id, DurableContinuationSignal.Deserialize(held.Payload).InstanceId);
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(Store);
        var grant = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(id.Value,
            (row, now) => row.Take(Guid.NewGuid(), "drain", now, InstanceControl.None, driving: true), Token));
        Clock.Inner.Advance(TimeSpan.FromSeconds(30));
        Assert.Contains(grant.Instance, await authority.DiscoverExpiredAsync(10, Token));
        return (id, held);
    }

    internal async Task StartAsync()
    {
        await worker.StartAsync(Token);
        await sweeps.Reader.ReadAsync(Token);
    }

    internal async Task SweepAsync()
    {
        await Clock.Started.Task.WaitAsync(Token);
        Clock.Delivery.Advance(TimeSpan.FromSeconds(1));
        await sweeps.Reader.ReadAsync(Token);
    }

    internal Task StopAsync() => stop ??= worker.StopAsync(Token);

    public async ValueTask DisposeAsync()
    {
        var stopping = StopAsync();
        Step.ReleaseAll();
        await stopping;
        await services.DisposeAsync();
        guard.Dispose();
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal sealed class GatedStep : IStep<int>
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource> gates = new();
        internal readonly ConcurrentQueue<int> Entries = new();
        internal Action? OnCancellation;
        private readonly Channel<int> started = Channel.CreateUnbounded<int>();

        internal ValueTask<int> NextAsync(CancellationToken token) => started.Reader.ReadAsync(token);
        internal void Release(int value) => gates.GetOrAdd(value, _ => Signal()).TrySetResult();
        internal void ReleaseAll()
        {
            foreach (var gate in gates.Values) gate.TrySetResult();
        }

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var gate = gates.GetOrAdd(context.State, _ => Signal());
            using var registration = OnCancellation is { } callback ? token.Register(callback) : default;
            Entries.Enqueue(context.State);
            started.Writer.TryWrite(context.State);
            await gate.Task.WaitAsync(OnCancellation is null ? token : CancellationToken.None);
            return new StepResult.Completed();
        }
    }

    internal sealed class HostClock : TimeProvider
    {
        internal readonly FakeTimeProvider Inner = new();
        internal readonly FakeTimeProvider Delivery = new();
        internal readonly TaskCompletionSource Started = Signal();
        internal readonly TaskCompletionSource Draining = Signal();
        internal readonly TaskCompletionSource BackingOff = Signal();
        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var delivery = period == TimeSpan.FromSeconds(1);
            var timer = (delivery ? Delivery : Inner).CreateTimer(callback, state, dueTime, period);
            if (delivery) Started.TrySetResult();
            if (period == Timeout.InfiniteTimeSpan && dueTime == TimeSpan.FromSeconds(25)) Draining.TrySetResult();
            if (period == Timeout.InfiniteTimeSpan && dueTime == TimeSpan.FromSeconds(1)) BackingOff.TrySetResult();
            return timer;
        }
    }

    private sealed class SweepProbe(IWorkflowInboxStore inner, ChannelWriter<bool> sweeps) : IWorkflowInboxStore, IWorkerInboxSelection
    {
        public async Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities,
            long after, int limit, DateTimeOffset? retryAt, CancellationToken token)
        {
            var rows = await ((IWorkerInboxSelection)inner).ListEligibleAsync(capabilities, after, limit, retryAt, token);
            if (retryAt is null) sweeps.TryWrite(true);
            return rows;
        }
        public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) => inner.GetByEventIdAsync(id, token);
        public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) => inner.GetAsync(instance, id, token);
        public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int max, CancellationToken token) => inner.ListReceivedAsync(after, max, token);
        public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int max, CancellationToken token) => inner.ListHandoffRetriesAsync(at, max, token);
    }

    internal sealed class ClaimGate
    {
        internal readonly TaskCompletionSource ReturnClaim = Signal();
        internal readonly TaskCompletionSource Releasing = Signal();
        internal readonly TaskCompletionSource AllowRelease = Signal();
        internal readonly TaskCompletionSource<bool> Applied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GroupedProbe(IWorkflowOutboxStore inner) : ClaimProbe(inner), IGroupedContinuationClaims;

    internal class ClaimProbe(IWorkflowOutboxStore inner) : IWorkflowOutboxStore
    {
        internal readonly ConcurrentQueue<int> Limits = new();
        internal readonly ConcurrentQueue<OutboxClaimRequest> Requests = new();
        internal readonly ConcurrentQueue<(OutboxRecordId Id, int Attempt)> Releases = new();
        internal Func<CancellationToken, Task>? BeforeRead;
        internal Task? AllowSettlement;
        internal Func<OutboxClaimRequest, OutboxClaimRequest>? Select;
        internal Func<IReadOnlyList<OutboxWrite>, IReadOnlyList<OutboxWrite>>? Reply;
        internal OutboxRecordId? FailMark;
        internal OutboxRecordId? FailRelease;
        internal readonly ConcurrentQueue<OutboxWrite> Deliveries = new();
        internal readonly ConcurrentDictionary<OutboxRecordId, int> Active = new();
        internal readonly TaskCompletionSource Acquired = Signal();
        internal bool FailFirst;
        internal ClaimGate? Gate;
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int max, CancellationToken token) => throw new NotSupportedException();
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            Limits.Enqueue(request.MaxCount);
            if (FailFirst && Limits.Count == 1) throw new IOException("Injected claim read failure.");
            Requests.Enqueue(request);
            if (BeforeRead is not null) await BeforeRead(token);
            var rows = await inner.ClaimAsync(Select?.Invoke(request) ?? request, token);
            foreach (var row in rows)
            {
                Deliveries.Enqueue(row);
                Active.TryAdd(row.OutboxRecordId, row.DispatchAttempt);
            }
            if (rows.Count > 0)
            {
                Acquired.TrySetResult();
                if (Gate is { } gate) await gate.ReturnClaim.Task;
            }
            return Reply?.Invoke(rows) ?? rows;
        }
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) =>
            SettleAsync(id, attempt, inner.MarkPoisonedAsync(id, attempt, code, detail, token));
        public Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token) =>
            id == FailMark ? throw new IOException("Mark interrupted.") :
                SettleAsync(id, attempt, inner.MarkAsync(id, attempt, state, token));
        public async Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token)
        {
            Releases.Enqueue((id, attempt));
            if (id == FailRelease) throw new IOException("Release interrupted.");
            if (Gate is { } gate)
            {
                gate.Releasing.TrySetResult();
                await gate.AllowRelease.Task;
            }
            var applied = await SettleAsync(id, attempt, inner.ReleaseAsync(id, attempt, token));
            Gate?.Applied.TrySetResult(applied);
            return applied;
        }
        private async Task<bool> SettleAsync(OutboxRecordId id, int attempt, Task<bool> apply)
        {
            var applied = await apply;
            if (AllowSettlement is { } barrier) await barrier;
            if (applied) Active.TryRemove(new KeyValuePair<OutboxRecordId, int>(id, attempt));
            return applied;
        }
    }
}
