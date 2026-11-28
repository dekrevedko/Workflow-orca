using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.Services;
using OrcaCore.Providers.InMemory;
using OrcaCore.Durable.Hosting;
using Scenario = OrcaCore.Hosting.Tests.DurableLifecycleOwnershipCertification.Scenario;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed class DurableLifecycleOwnershipTests
{
    [Theory]
    [InlineData(Scenario.StopBetweenInboxAndContinuation)]
    public async Task InMemory(Scenario scenario)
    {
        var initial = new ServiceCollection(); initial.AddOrcaCoreInMemoryDurableProvider();
        using var shared = initial.BuildServiceProvider(); var store = shared.GetRequiredService<IWorkflowEventStore>();
        await DurableLifecycleOwnershipCertification.RunAsync(() =>
        {
            var services = new ServiceCollection(); services.AddOrcaCoreInMemoryDurableProvider();
            services.Replace(ServiceDescriptor.Singleton(store.GetType(), store)); return services;
        }, scenario);
    }

}

public static class DurableLifecycleOwnershipCertification
{
    public enum Scenario { StopBetweenInboxAndContinuation }

    public static async Task RunAsync(Func<IServiceCollection> createProvider, Scenario scenario)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60)); var token = deadline.Token;
        var clock = new Clock();
        var contract = WorkflowEventContract.Create(EventName.Create("D06-resume"), EventContractVersion.Initial);
        var correlation = CorrelationId.Create("D06-one");
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(_ => new State { Value = 7 }).Wait(contract, _ => correlation).Then<Body>().End(state => state.Value.Value).Build();
        using var a = new Actor(createProvider, clock, definition);
        using var b = new Actor(createProvider, clock, definition);
        await a.InitializeAsync(token); await b.InitializeAsync(token);
        var first = a.Port.Inner; var other = b.Port.Inner;
        var registered = a.Facade.Register(definition).GetHandleOrThrow();
        var startKey = StartIdempotencyKey.Create(Guid.NewGuid().ToString());
        var handle = (await registered.StartOrGetAsync("input", startKey, token)).GetHandleOrThrow();
        var id = handle.InstanceId;
        for (var n = 0; n < 8 && (await ((IWorkflowProjectionStore)first).GetAsync(id, token)).Value.ActiveWaits.Count == 0; n++)
            _ = await registered.StartOrGetAsync("input", startKey, token);
        (await ((IWorkflowProjectionStore)first).GetAsync(id, token)).Value.ActiveWaits.Should().ContainSingle();
        (await first.LoadCheckpointAsync(id, token)).Value.RuntimeState.ActiveWaits.Should().ContainSingle();
        // Only the later handoff may be adopted: settle the start's old signals first.
        foreach (var old in await ((IWorkflowOutboxStore)first).ClaimAsync(new OutboxClaimRequest(100, clock.GetUtcNow(), TimeSpan.FromMinutes(1)), token))
            (await ((IWorkflowOutboxStore)first).MarkAsync(old.OutboxRecordId, old.DispatchAttempt, OutboxRecordState.Dispatched, token)).Should().BeTrue();
        var eventId = EventId.Create(Guid.NewGuid().ToString());
        var callbackServices = createProvider();
        var callbackEventDescriptor = callbackServices.Single(v => v.ServiceType == typeof(IWorkflowEventStore));
        callbackServices.Replace(ServiceDescriptor.Singleton<IWorkflowEventStore>(sp =>
        {
            var actual = (IWorkflowEventStore)(callbackEventDescriptor.ImplementationInstance ?? callbackEventDescriptor.ImplementationFactory!(sp));
            return new Port(actual) { Inner = actual };
        }));
        callbackServices.AddSingleton<TimeProvider>(clock); callbackServices.AddOrcaCoreDurableEventIngress();
        using var callbackContainer = callbackServices.BuildServiceProvider();
        var callbackPort = (Port)callbackContainer.GetRequiredService<IWorkflowEventStore>(); var rejectedInlineMatches = 0;
        callbackPort.Before = (batch, _) =>
        {
            if (!batch.Events.Any(e => e is WorkflowWaitMatchedEvent)) return Task.CompletedTask;
            Interlocked.Increment(ref rejectedInlineMatches);
            return Task.FromException(new IOException("D06 callback inline optimization failed before match apply"));
        };
        var callback = callbackContainer.GetRequiredService<IWorkflowEventIngress>();
        (await callback.AcceptAsync(WorkflowInboundEvent.Create(contract, eventId, correlation, null, clock.GetUtcNow(), new WorkflowEventRoute.Direct(id)), token))
            .Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        rejectedInlineMatches.Should().Be(1);
        (await ((IWorkflowInboxStore)first).GetAsync(id, eventId, token)).Value.State.Should().Be(InboxRecordState.Received);
        (await first.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token)).OfType<WorkflowWaitMatchedEvent>().Should().BeEmpty();
        var matchEntered = NewSignal(); var releaseMatch = NewSignal();
        a.Port.Before = async (batch, ct) =>
        {
            if (!batch.Events.Any(e => e is WorkflowWaitMatchedEvent)) return;
            matchEntered.TrySetResult(); await releaseMatch.Task.WaitAsync(ct);
        };
        var service = a.Service(); Task? stop = null;
        try
        {
            await service.StartAsync(token); await matchEntered.Task.WaitAsync(token);
            stop = service.StopAsync(token); await clock.Draining.Task.WaitAsync(token);
            a.Outbox.Stopping = true; releaseMatch.TrySetResult(); await stop.WaitAsync(token);
            var match = a.Port.Committed.Where(v => v.Events.Any(e => e is WorkflowWaitMatchedEvent)).Should().ContainSingle().Which;
            var signal = match.OutboxRecords.Where(v => v.Kind == OutboxKinds.Continue).Should().ContainSingle().Which;
            a.Outbox.Claims.Where(v => v.OutboxRecordId == signal.OutboxRecordId).Should().BeEmpty(
                "[D06.no-post-stop-claim] the newly committed handoff cannot be adopted by the already stopping host");
            a.Outbox.PostStopClaims.Should().Be(0, "[D06.no-post-stop-claim] no new claim call starts after stop");
            a.Recorder.Entries.Should().BeEmpty("[D06.no-post-stop-body] no new physical body starts after stop");
            (await ((IWorkflowInboxStore)other).GetAsync(id, eventId, token)).Value.State.Should().Be(InboxRecordState.Applied);
            (await ((IWorkflowOutboxStore)other).GetStateAsync(signal.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Pending);
            var survivor = b.Service(); await survivor.StartAsync(token);
            try
            {
                var reopened = await b.Facade.Register(definition).GetHandleOrThrow().GetInstanceAsync(id, token);
                (await reopened.WaitForOutputAsync(token)).Should().Be(99);
                b.Outbox.Claims.Where(v => v.OutboxRecordId == signal.OutboxRecordId).Should().ContainSingle().Which.Payload.Should().Equal(signal.Payload);
                (await ((IWorkflowProjectionStore)other).GetAsync(id, token)).Value.Status.Should().Be(WorkflowInstanceStatus.Completed);
                b.Recorder.Entries.Should().ContainSingle();
            }
            finally { await survivor.StopAsync(token); }
        }
        finally
        {
            releaseMatch.TrySetResult(); a.Recorder.Release.TrySetResult(); b.Recorder.Release.TrySetResult();
            if (stop is null) stop = service.StopAsync(token);
            await stop.WaitAsync(token);
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    public sealed class State { public int Value { get; set; } }
    private sealed record Entry(string Operation, int Attempt);
    private sealed class Recorder
    {
        internal ConcurrentQueue<Entry> Entries { get; } = new();
        internal TaskCompletionSource Entered { get; } = NewSignal();
        internal TaskCompletionSource Release { get; } = NewSignal();
        internal TaskCompletionSource Returned { get; } = NewSignal();
        internal bool Held { get; set; }
        internal bool Cooperative { get; set; }
    }
    private sealed class Body(Recorder recorder) : IStep<State>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            recorder.Entries.Enqueue(new(context.Execution.OperationId.ToString(), context.Execution.AttemptNumber));
            recorder.Entered.TrySetResult();
            try
            {
                if (recorder.Held)
                {
                    if (recorder.Cooperative) await recorder.Release.Task.WaitAsync(token);
                    else await recorder.Release.Task;
                }
                context.State.Value = 99;
                return new StepResult.Completed();
            }
            finally { recorder.Returned.TrySetResult(); }
        }
    }
    private sealed class Clock : TimeProvider
    {
        internal readonly FakeTimeProvider Inner = new(new DateTimeOffset(2032, 1, 2, 3, 4, 5, TimeSpan.Zero));
        internal TaskCompletionSource Draining { get; } = NewSignal();
        public override DateTimeOffset GetUtcNow() => Inner.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(5) && period == Timeout.InfiniteTimeSpan) Draining.TrySetResult();
            return timer;
        }
    }
    private sealed class Actor : IDisposable
    {
        internal readonly Recorder Recorder = new();
        internal readonly Port Port;
        internal readonly OutboxPort Outbox;
        internal readonly IWorkflowDefinitionRegistry Facade;
        private readonly ServiceProvider services;
        internal Actor(Func<IServiceCollection> createProvider, Clock clock, DurableWorkflowDefinition<string, int> definition)
        {
            var registrations = createProvider();
            var eventDescriptor = registrations.Single(v => v.ServiceType == typeof(IWorkflowEventStore));
            var outboxDescriptor = registrations.Single(v => v.ServiceType == typeof(IWorkflowOutboxStore));
            object Original(ServiceDescriptor descriptor, IServiceProvider provider) => descriptor.ImplementationInstance ?? descriptor.ImplementationFactory!(provider);
            registrations.Replace(ServiceDescriptor.Singleton<IWorkflowEventStore>(sp =>
            {
                var actual = (IWorkflowEventStore)Original(eventDescriptor, sp); return new Port(actual) { Inner = actual };
            }));
            registrations.Replace(ServiceDescriptor.Singleton<IWorkflowOutboxStore>(sp => new OutboxPort((IWorkflowOutboxStore)Original(outboxDescriptor, sp))));
            registrations.AddSingleton<TimeProvider>(clock); registrations.AddSingleton(Recorder); registrations.AddTransient<Body>();
            registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [StepExecutionThrottle.For<Body>(1)] },
                ResourcePools = new DurableResourcePoolOptions { PartitionId = ResourceGovernancePartitionId.Create("d06"), Pools = [] }
            }).AddWorkflow(definition);
            registrations.Configure<DurableHostedServiceOptions>(v => { v.ContinuationDrainTimeout = TimeSpan.FromSeconds(5); v.ContinuationPumpInterval = TimeSpan.FromSeconds(1); });
            services = registrations.BuildServiceProvider();
            Port = (Port)services.GetRequiredService<IWorkflowEventStore>(); Outbox = (OutboxPort)services.GetRequiredService<IWorkflowOutboxStore>();
            Facade = services.GetRequiredService<IWorkflowDefinitionRegistry>();
        }
        internal async Task InitializeAsync(CancellationToken token)
        {
            foreach (var initializer in services.GetServices<IHostedService>().Where(v => v.GetType().Assembly.GetName().Name!.StartsWith("OrcaCore.Providers.", StringComparison.Ordinal)))
                await initializer.StartAsync(token);
        }
        internal OrcaCoreContinuationPumpHostedService Service() => services.GetServices<IHostedService>().OfType<OrcaCoreContinuationPumpHostedService>().Single();
        public void Dispose() { Recorder.Release.TrySetResult(); services.Dispose(); }
    }
    private sealed class Port(IWorkflowEventStore store) : DagEventStoreProbe, IWorkflowStartIdempotencyStore, IWorkflowInboxStore
    {
        internal Func<ProviderCommitBatch, CancellationToken, Task>? Before;
        internal ConcurrentQueue<ProviderCommitBatch> Committed { get; } = new();
        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var copy = batch with { Events = batch.Events.ToArray(), OutboxRecords = batch.OutboxRecords.Select(v => v with { Payload = v.Payload.ToArray() }).ToArray(),
                Checkpoint = batch.Checkpoint is { } c ? c with { Payload = c.Payload.ToArray() } : null };
            if (Before is { } before) await before(batch, token);
            var result = await store.AppendAsync(batch, token);
            if (result.IsSuccess) Committed.Enqueue(copy);
            return result;
        }
        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) => ((IWorkflowStartIdempotencyStore)store).GetStartedAsync(key, token);
    public Task<InboxAcceptanceCommitResult> AcceptAsync(InboxAcceptance value, CancellationToken token) =>
        ((IWorkflowInboxStore)store).AcceptAsync(value, token);
    public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(InboxDefinitionFanoutAcceptance value, CancellationToken token) =>
        ((IWorkflowInboxStore)store).AcceptDefinitionFanoutAsync(value, token);
    public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(InboxStartOrDeliverAcceptance value, CancellationToken token) =>
        ((IWorkflowInboxStore)store).AcceptStartOrDeliverAsync(value, token);
    public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) =>
        ((IWorkflowInboxStore)store).GetStartIntentAsync(key, token);
    public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) =>
        ((IWorkflowInboxStore)store).GetByEventIdAsync(id, token);
    public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) =>
        ((IWorkflowInboxStore)store).GetAsync(instance, id, token);
    public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(EventId id, CancellationToken token) =>
        ((IWorkflowInboxStore)store).ListDefinitionFanoutTargetsAsync(id, token);
    public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) =>
        ((IWorkflowInboxStore)store).GetMatchSnapshotAsync(request, token);
    public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int max, CancellationToken token) =>
        ((IWorkflowInboxStore)store).ListReceivedAsync(after, max, token);
    public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int max, CancellationToken token) =>
        ((IWorkflowInboxStore)store).ListHandoffRetriesAsync(at, max, token);
    public Task MarkPoisonedAsync(EventId id, InboxRecordState state, string code, string? detail, CancellationToken token) =>
        ((IWorkflowInboxStore)store).MarkPoisonedAsync(id, state, code, detail, token);
    public Task RecordHandoffFailureAsync(EventId id, InboxRecordState state, int count, int max, DateTimeOffset retry, string code, string? detail, CancellationToken token) =>
        ((IWorkflowInboxStore)store).RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
    public Task MarkPoisonedAsync(InboxRecordIdentity id, InboxRecordState state, string code, string? detail, CancellationToken token) =>
        ((IWorkflowInboxStore)store).MarkPoisonedAsync(id, state, code, detail, token);
    public Task RecordHandoffFailureAsync(InboxRecordIdentity id, InboxRecordState state, int count, int max, DateTimeOffset retry, string code, string? detail, CancellationToken token) =>
        ((IWorkflowInboxStore)store).RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
    }
    private sealed class OutboxPort(IWorkflowOutboxStore store) : IWorkflowOutboxStore
    {
        internal bool Stopping;
        internal int PostStopClaims;
        internal ConcurrentQueue<OutboxWrite> Claims { get; } = new();
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int count, CancellationToken token) => ClaimAsync(new OutboxClaimRequest(count, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)), token);
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            if (Stopping) Interlocked.Increment(ref PostStopClaims);
            var rows = await store.ClaimAsync(request, token);
            foreach (var row in rows) Claims.Enqueue(row with { Payload = row.Payload.ToArray() });
            return rows;
        }
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => store.GetStateAsync(id, token);
        public Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token) => store.MarkAsync(id, attempt, state, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) => store.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => store.ReleaseAsync(id, attempt, token);
    }
}
