using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.Tests;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class PromotionRecoveryCertification
{
    private const string SweepService = "OrcaCoreOperationalSweepHostedService";
    private const string PumpService = "OrcaCoreContinuationPumpHostedService";

    private sealed class Root(ServiceProvider services, RootLog log, CancellationToken token) : IAsyncDisposable
    {
        private const BindingFlags InternalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly Type QueueType = HostingType("ScopedReservationPromotionQueue");
        private static readonly Type PumpType = HostingType("ScopedReservationPromotionPump");
        private static readonly PropertyInfo ReaderProperty = QueueType.GetProperty("Reader", InternalInstance)!;
        private static readonly MethodInfo Enqueue = QueueType.GetMethod("Enqueue", InternalInstance, [typeof(DurableResourceLeaseOwner)])!;
        private static readonly MethodInfo Drain = PumpType.GetMethod("DrainAsync", InternalInstance,
            [typeof(int), typeof(CancellationToken), typeof(CancellationToken)])!;
        private readonly List<IHostedService> running = [];
        private ChannelReader<DurableResourceLeaseOwner>? reader;
        private OutboxProbe? outbox;
        private bool disposed;
        internal ServiceProvider Services => services;
        internal RootLog Log => log;
        internal EventProbe Probe => (EventProbe)services.GetRequiredService<IWorkflowEventStore>();
        internal OutboxProbe Outbox => outbox ??= (OutboxProbe)services.GetRequiredService<IWorkflowOutboxStore>();
        internal DurableWorkflowRuntime Runtime => services.GetRequiredService<DurableWorkflowRuntime>();
        internal ChannelReader<DurableResourceLeaseOwner> Reader => reader ??=
            (ChannelReader<DurableResourceLeaseOwner>)ReaderProperty.GetValue(services.GetRequiredService(QueueType))!;

        internal DurableResourceLeaseOwner RequireHint()
        {
            Assert.True(Reader.TryPeek(out var hint), "P05.EmittedOwner: a completed native promotion must emit the exact local hint.");
            log.Write("emitted-hint", hint!);
            return hint!;
        }

        internal async Task ReplayAsync(DurableResourceLeaseOwner hint)
        {
            Assert.False(Reader.TryPeek(out _));
            Enqueue.Invoke(services.GetRequiredService(QueueType), [hint]);
            Assert.True(Reader.TryPeek(out var replayed));
            Assert.Equal(hint, replayed);
            log.Write("replay-hint", hint);
            var task = (Task)Drain.Invoke(services.GetRequiredService(PumpType), [1, token, token])!;
            await task.WaitAsync(token);
            Assert.False(Reader.TryPeek(out _));
            Assert.Empty(Log.HintFailures);
            log.Write("replay-drained", hint);
        }

        internal async Task StartAsync(string? name, Assembly? assembly = null)
        {
            var service = Assert.Single(services.GetServices<IHostedService>(),
                row => name is null ? row.GetType().Assembly == assembly : row.GetType().Name == name);
            if (name is null) _ = Reader;
            running.Add(service);
            await service.StartAsync(token);
            log.Write("service-start", new { service = service.GetType().FullName });
        }

        internal async Task StopAsync()
        {
            var failures = new List<Exception>();
            for (var i = running.Count - 1; i >= 0; i--)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var service = running[i];
                try
                {
                    await service.StopAsync(stop.Token);
                    if (service is BackgroundService { ExecuteTask: { } execution })
                    {
                        Assert.True(execution.IsCompleted, $"The {service.GetType().Name} did not join.");
                        if (execution.IsFaulted) await execution;
                    }
                    running.RemoveAt(i);
                    log.Write("service-stop", new { service = service.GetType().FullName });
                }
                catch (Exception error) { failures.Add(error); }
            }
            if (failures.Count != 0) throw new AggregateException("P05 root service stops failed.", failures);
        }

        internal void Release()
        {
            if (disposed) return;
            Probe.ReleaseGates();
            Log.ReleasePostCommit?.Invoke();
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            Release();
            try { await StopAsync(); }
            finally
            {
                await services.DisposeAsync();
                disposed = true;
            }
        }

        private static Type HostingType(string name) =>
            typeof(OrcaCoreDurableEngineServiceCollectionExtensions).Assembly.GetType(
                $"OrcaCore.Hosting.ResourceLeases.{name}", throwOnError: true)!;
    }

    private sealed class EventProbe(IWorkflowEventStore inner, RootLog log, InstanceId? target, bool holdBefore, bool holdAfter)
        : DagEventStoreProbe, IWorkflowEventStore, IWorkflowInboxStore, IWorkerInboxSelection, IWorkflowStartIdempotencyStore
    {
        internal IWorkflowEventStore Native => inner;
        internal TaskCompletionSource<ProviderCommitBatch> Proposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Result<AppendEventsResult>> Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Forward { get; } = Signal();
        internal TaskCompletionSource Resume { get; } = Signal();
        internal ConcurrentQueue<CheckpointWrite> Reads { get; } = new();
        internal ConcurrentQueue<ProviderCommitBatch> Appends { get; } = new();

        async Task<Option<CheckpointWrite>> IWorkflowEventStore.LoadCheckpointAsync(InstanceId id, CancellationToken token)
        {
            var read = await inner.LoadCheckpointAsync(id, token);
            if (id.Equals(target) && read.HasValue)
            {
                Reads.Enqueue(read.Value);
                log.Write("checkpoint-read", new { id, W = read.Value.StreamVersion.Value, read.Value.Payload });
            }
            return read;
        }

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var acquired = batch.Events.OfType<WorkflowResourcePoolAcquiredEvent>().FirstOrDefault(row => row.InstanceId.Equals(target));
            if (acquired is not null)
            {
                Appends.Enqueue(batch);
                log.Write("acquisition-proposal", new
                {
                    expectedW = batch.ExpectedVersion.Value, acquired, batch.Checkpoint, batch.OutboxRecords
                });
                if (Proposed.TrySetResult(batch) && holdBefore) await Forward.Task.WaitAsync(token);
            }

            Result<AppendEventsResult> result;
            try { result = await inner.AppendAsync(batch, token); }
            catch (Exception error)
            {
                if (acquired is not null) Returned.TrySetException(error);
                throw;
            }
            if (acquired is not null)
            {
                log.Write("native-append-result", result.IsSuccess
                    ? new { ok = true, W = (long?)result.Value.NewVersion.Value, error = (string?)null }
                    : new { ok = false, W = (long?)null, error = (string?)result.Error.Message });
                if (Returned.TrySetResult(result) && holdAfter) await Resume.Task.WaitAsync(token);
            }
            return result;
        }

        internal void ReleaseGates()
        {
            Forward.TrySetResult();
            Resume.TrySetResult();
        }

        private IWorkflowInboxStore Inbox => (IWorkflowInboxStore)inner;
        public Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken token) =>
            ((IWorkflowStartIdempotencyStore)inner).GetStartedAsync(key, token);

        public Task<InboxAcceptanceCommitResult> AcceptAsync(InboxAcceptance value, CancellationToken token) => Inbox.AcceptAsync(value, token);
        public Task<InboxAcceptanceCommitResult> AcceptDefinitionFanoutAsync(InboxDefinitionFanoutAcceptance value, CancellationToken token) =>
            Inbox.AcceptDefinitionFanoutAsync(value, token);
        public Task<InboxAcceptanceCommitResult> AcceptStartOrDeliverAsync(InboxStartOrDeliverAcceptance value, CancellationToken token) =>
            Inbox.AcceptStartOrDeliverAsync(value, token);
        public Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(string key, CancellationToken token) => Inbox.GetStartIntentAsync(key, token);
        public Task<Option<InboxRecord>> GetByEventIdAsync(EventId id, CancellationToken token) => Inbox.GetByEventIdAsync(id, token);
        public Task<Option<InboxRecord>> GetAsync(InstanceId instance, EventId id, CancellationToken token) => Inbox.GetAsync(instance, id, token);
        public Task<IReadOnlyList<InboxRecord>> ListDefinitionFanoutTargetsAsync(EventId id, CancellationToken token) =>
            Inbox.ListDefinitionFanoutTargetsAsync(id, token);
        public Task<InboxMatchSnapshot> GetMatchSnapshotAsync(InboxMatchRequest request, CancellationToken token) => Inbox.GetMatchSnapshotAsync(request, token);
        public async Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities,
            long after, int limit, DateTimeOffset? retryAt, CancellationToken token)
        {
            var rows = await ((IWorkerInboxSelection)Inbox).ListEligibleAsync(capabilities, after, limit, retryAt, token);
            if (log.InboxDiscovered.TrySetResult()) log.Write("inbox-discovered", new { count = rows.Count });
            return rows;
        }

        public async Task<IReadOnlyList<InboxRecord>> ListReceivedAsync(long after, int max, CancellationToken token)
        {
            var rows = await Inbox.ListReceivedAsync(after, max, token);
            if (log.InboxDiscovered.TrySetResult()) log.Write("inbox-discovered", new { count = rows.Count });
            return rows;
        }

        public async Task<IReadOnlyList<InboxRecord>> ListHandoffRetriesAsync(DateTimeOffset at, int max, CancellationToken token)
        {
            var rows = await Inbox.ListHandoffRetriesAsync(at, max, token);
            if (log.InboxDiscovered.TrySetResult()) log.Write("inbox-discovered", new { count = rows.Count });
            return rows;
        }

        public Task MarkPoisonedAsync(EventId id, InboxRecordState state, string code, string? detail, CancellationToken token) =>
            Inbox.MarkPoisonedAsync(id, state, code, detail, token);
        public Task RecordHandoffFailureAsync(EventId id, InboxRecordState state, int count, int max, DateTimeOffset retry,
            string code, string? detail, CancellationToken token) => Inbox.RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);
        public Task MarkPoisonedAsync(InboxRecordIdentity id, InboxRecordState state, string code, string? detail, CancellationToken token) =>
            Inbox.MarkPoisonedAsync(id, state, code, detail, token);
        public Task RecordHandoffFailureAsync(InboxRecordIdentity id, InboxRecordState state, int count, int max, DateTimeOffset retry,
            string code, string? detail, CancellationToken token) => Inbox.RecordHandoffFailureAsync(id, state, count, max, retry, code, detail, token);

        internal static EventProbe Create(IWorkflowEventStore native, RootLog log, InstanceId? target, bool holdBefore, bool holdAfter) =>
            new(native, log, target, holdBefore, holdAfter) { Inner = native };
    }

    private sealed class RootLog(string name) : ILoggerProvider, IDurableResourceLeaseCertificationGate
    {
        internal string Name => name;
        internal TaskCompletionSource Sweep { get; } = Signal();
        internal TaskCompletionSource InboxDiscovered { get; } = Signal();
        internal ConcurrentQueue<Exception?> HintFailures { get; } = new();
        internal ConcurrentQueue<(long Sequence, DurableResourceLeaseCommitBarrierFact Fact)> Confirmed { get; } = new();
        internal Func<DurableResourceLeaseCommitBarrierFact, CancellationToken, ValueTask>? AfterPostCommit { get; set; }
        internal Action? ReleasePostCommit { get; set; }

        internal void Write(string phase, object data) =>
            PromotionRecoveryCertification.Write(phase, new { root = name, data });

        public async ValueTask OnPostCommitAsync(DurableResourceLeaseCommitBarrierFact fact, CancellationToken cancellationToken)
        {
            var seq = NextSequence();
            if (fact.Barrier == DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed) Confirmed.Enqueue((seq, fact));
            Write(fact.Barrier.ToString(), new { seq, fact });
            if (AfterPostCommit is not null) await AfterPostCommit(fact, cancellationToken);
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(RootLog root, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category == "OrcaCore.Hosting.Services." + SweepService && id.Id == 1801)
                {
                    root.Write("sweep-completed", new { category, id.Id });
                    root.Sweep.TrySetResult();
                }
                if (category == "OrcaCore.Hosting.ResourceLeases.ScopedReservationPromotionPump" && level >= LogLevel.Warning)
                    root.HintFailures.Enqueue(exception);
                if (level >= LogLevel.Warning)
                    root.Write("service-warning", new { category, id.Id, message = formatter(state, exception), error = exception?.ToString() });
            }
        }
    }

    private sealed class OutboxProbe(IWorkflowOutboxStore inner, RootLog log) : IWorkflowOutboxStore
    {
        private readonly ConcurrentDictionary<OutboxRecordId, TaskCompletionSource> dispatched = new();
        internal IWorkflowOutboxStore Inner => inner;
        internal ConcurrentQueue<OutboxWrite> Claims { get; } = new();
        internal ConcurrentQueue<(OutboxRecordId Id, int Attempt, bool Ok)> Releases { get; } = new();
        internal ConcurrentDictionary<OutboxRecordId, long> ClaimSequences { get; } = new();
        internal ConcurrentQueue<(OutboxRecordId Id, int Attempt, OutboxRecordState State, bool Ok)> Marks { get; } = new();

        internal Task Dispatched(OutboxRecordId id) => dispatched.GetOrAdd(id, _ => Signal()).Task;
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int max, CancellationToken token) => ClaimAsync(Claim() with { MaxCount = max }, token);
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            var rows = await inner.ClaimAsync(request, token);
            foreach (var row in rows)
            {
                Claims.Enqueue(row);
                var seq = NextSequence();
                ClaimSequences.TryAdd(row.OutboxRecordId, seq);
                log.Write("continue-claim", new { seq, row });
            }
            return rows;
        }

        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            var ok = await inner.MarkAsync(id, attempt, state, token);
            Marks.Enqueue((id, attempt, state, ok));
            log.Write("continue-mark", new { id, attempt, state, ok });
            if (ok && state == OutboxRecordState.Dispatched) dispatched.GetOrAdd(id, _ => Signal()).TrySetResult();
            return ok;
        }

        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) =>
            inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        public async Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token)
        {
            var ok = await inner.ReleaseAsync(id, attempt, token);
            Releases.Enqueue((id, attempt, ok));
            log.Write("continue-release", new { id, attempt, ok });
            return ok;
        }

        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) =>
            inner.GetDispatchSnapshotAsync(id, token);
    }

}
