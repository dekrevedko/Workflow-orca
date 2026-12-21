using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.Tests;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-688")]
public sealed class InboxAdmissionTests
{
    public enum Pause { Selection, Lookup, Append, Body }

    [Fact]
    public async Task StopDoesNotWaitForAnUnrelatedCallerHoldingTheSameStartKey()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var probe = new Probe(Pause.Lookup) { Inner = root.GetRequiredService<IWorkflowEventStore>() };
        var starts = new DurableStartService(new DurableCommandProcessor(probe));
        var input = new StartOrGetRequest("same-key", DefinitionId.New(), DefinitionVersion.Initial,
            "definition", "input", null, DateTimeOffset.UtcNow);
        using var holder = new CancellationTokenSource();
        using var admission = new CancellationTokenSource();
        var first = starts.StartOrGetAsync(input, token, holder.Token);
        try
        {
            await probe.Entered.Task.WaitAsync(token);
            var waiting = starts.StartOrGetAsync(input, token, admission.Token);
            Assert.False(waiting.IsCompleted);
            admission.Cancel();
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(token));
            Assert.Equal(admission.Token, cancelled.CancellationToken);
            Assert.False(first.IsCompleted);
        }
        finally
        {
            holder.Cancel();
            probe.Release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
        Assert.False((await root.GetRequiredService<IWorkflowStartIdempotencyStore>()
            .GetStartedAsync(input.IdempotencyKey, token)).HasValue);
    }

    [Theory]
    [InlineData(Pause.Selection)]
    [InlineData(Pause.Lookup)]
    [InlineData(Pause.Append)]
    [InlineData(Pause.Body)]
    public async Task StopClosesTheBatchAndInlineStartWithoutLosingTheAcceptedEvent(Pause pause)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var contract = WorkflowEventContract.Create(EventName.Create("settle"), EventContractVersion.Initial);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<Body>().Then<Body>()
            .Wait(contract, state => CorrelationId.Create($"invoice-{state.Value}"))
            .End().Build();
        var ingress = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider();
        ingress.AddOrcaCoreEventReader(contract);
        ingress.AddOrcaCoreDurableEventIngress();
        await using var shared = ingress.BuildServiceProvider();
        var store = shared.GetRequiredService<IWorkflowEventStore>();
        var inbox = shared.GetRequiredService<IWorkflowInboxStore>();
        var starts = shared.GetRequiredService<IWorkflowStartIdempotencyStore>();
        var probe = new Probe(pause) { Inner = store };
        var calls = new ConcurrentQueue<int>();
        using var lifetime = new Lifetime();
        await using var first = Worker(true);
        await using var next = Worker(false);
        foreach (var n in new[] { 1, 2 })
        {
            var input = WorkflowInboundEvent.Create(contract, EventId.Create($"event-{n}"), CorrelationId.Create($"invoice-{n}"),
                null, DateTimeOffset.UtcNow, new WorkflowEventRoute.StartOrDeliver<int>(flow.DefinitionId,
                    DefinitionVersion.Initial, StartIdempotencyKey.Create($"start-{n}"), n));
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
                await shared.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(input, token));
        }

        var worker = Assert.Single(first.GetServices<IHostedService>(), s => s.GetType().Name == "OrcaCoreContinuationPumpHostedService");
        await worker.StartAsync(token);
        try
        {
            await probe.Entered.Task.WaitAsync(token);
            lifetime.StopApplication();
        }
        finally
        {
            probe.Release.TrySetResult();
            await worker.StopAsync(token);
        }

        Assert.Equal(pause == Pause.Body ? [1] : Array.Empty<int>(), calls.ToArray());
        Assert.Equal(pause is Pause.Append or Pause.Body, (await starts.GetStartedAsync("start-1", token)).HasValue);
        Assert.False((await starts.GetStartedAsync("start-2", token)).HasValue);
        Assert.Equal(0, probe.Failures);
        foreach (var n in new[] { 1, 2 })
        {
            var pending = (await inbox.GetByEventIdAsync(EventId.Create($"event-{n}"), token)).Value;
            Assert.Equal(0, pending.HandoffFailureCount);
            Assert.Null(pending.HandoffRetryNotBefore);
        }

        // Recover through the same provider, with no new ingress or public start.
        for (var i = 0; i < 4; i++)
        {
            await next.GetRequiredService<DurableInboxContinuationPump>().PumpOnceAsync(10, token);
            await next.GetRequiredService<DurableContinuationPump>().PumpOnceAsync(
                new OutboxClaimRequest(10, default, TimeSpan.FromMinutes(1)), token);
        }
        Assert.Equal([1, 1, 2, 2], calls.Order().ToArray());
        foreach (var n in new[] { 1, 2 })
        {
            var id = (await starts.GetStartedAsync($"start-{n}", token)).Value.InstanceId;
            var history = await store.LoadTailAsync(new(id), StreamVersion.Empty, token);
            Assert.Single(history.OfType<WorkflowStartedEvent>());
            Assert.Equal(2, history.OfType<WorkflowStepCompletedEvent>().Count());
            Assert.Single(history.OfType<WorkflowWaitMatchedEvent>());
            Assert.Single(history.OfType<WorkflowCompletedEvent>());
        }

        ServiceProvider Worker(bool stopping)
        {
            var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider();
            services.AddSingleton(store.GetType(), store);
            services.AddSingleton(new Body(calls, stopping ? probe : null));
            if (stopping)
            {
                services.AddSingleton<IHostApplicationLifetime>(lifetime);
                services.AddSingleton<IWorkflowEventStore>(probe);
                services.AddSingleton<IWorkflowInboxStore>(probe);
            }
            services.AddOrcaCoreEventReader(contract);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("inbox-stop"), Pools = [] }
            }).AddWorkflow(flow);
            var root = services.BuildServiceProvider();
            _ = root.GetRequiredService<IWorkflowDefinitionRegistry>();
            return root;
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

    private sealed class Body(ConcurrentQueue<int> calls, Probe? probe) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            calls.Enqueue(context.State);
            if (probe is not null) await probe.PauseAsync(Pause.Body);
            token.ThrowIfCancellationRequested();
            return new StepResult.Completed();
        }
    }

    private sealed class Probe(Pause pause) : DagEventStoreProbe, IWorkflowStartIdempotencyStore,
        IWorkflowInboxStore, IWorkerInboxSelection
    {
        private IWorkflowInboxStore Inbox => (IWorkflowInboxStore)Inner;
        internal int Failures;
        internal async Task PauseAsync(Pause point)
        {
            if (point != pause) return;
            Entered.TrySetResult();
            await Release.Task;
        }

        public async Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities, long after,
            int limit, DateTimeOffset? retryAt, CancellationToken token)
        {
            var rows = await ((IWorkerInboxSelection)Inner).ListEligibleAsync(capabilities, after, limit, retryAt, token);
            if (rows.Count > 0) await PauseAsync(Pause.Selection);
            return rows;
        }

        public async Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token)
        {
            var result = await ((IWorkflowStartIdempotencyStore)Inner).GetStartedAsync(key, token);
            await PauseAsync(Pause.Lookup);
            return result;
        }

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            if (batch.Events.Any(e => e is WorkflowStartedEvent)) await PauseAsync(Pause.Append);
            return await Inner.AppendAsync(batch, token);
        }

        public Task RecordHandoffFailureAsync(InboxRecordIdentity id, InboxRecordState state, int count,
            int max, DateTimeOffset retry, string code, string? detail, CancellationToken token)
        {
            Interlocked.Increment(ref Failures);
            return Inbox.RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
        }

        public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) =>
            Inbox.GetStartIntentAsync(key, token);
        public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest value, CancellationToken token) =>
            Inbox.GetMatchSnapshotAsync(value, token);
        public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) =>
            Inbox.GetByEventIdAsync(id, token);
        public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) =>
            Inbox.GetAsync(instance, id, token);
        public Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int max, CancellationToken token) =>
            Inbox.ListReceivedAsync(after, max, token);
        public Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int max, CancellationToken token) =>
            Inbox.ListHandoffRetriesAsync(at, max, token);
    }
}
