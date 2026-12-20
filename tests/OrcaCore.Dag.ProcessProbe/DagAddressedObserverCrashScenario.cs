using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.TestSupport;

namespace OrcaCore.Dag.ProcessProbe;

internal static class DagAddressedObserverCrashScenario
{
    private const string Ready = "dag-run-ready-v1";

    internal static async Task RunAsync(string phase, string provider, string connection, string schema,
        string statePath, CancellationToken token)
    {
        var recovering = phase == "observer-recover";
        if (!recovering && phase != "observer-before-addressed-ack") throw new ArgumentOutOfRangeException(nameof(phase));
        var seed = recovering ? JsonSerializer.Deserialize<Seed>(await File.ReadAllTextAsync(statePath, token))! : null;
        var waiterContext = new AsyncLocal<bool>();
        var waiterReads = 0;
        var waiterSubscribes = 0;
        var thirdRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriptions = Channel.CreateUnbounded<(DagRunSubscriptionV1 Subscription, DagRunSubscribeResultV1 Result)>();
        var clock = new WaiterClock(waiterContext);
        Guid target = seed?.RunId.Value ?? Guid.Empty;
        DagRunSubscriptionV1? watched = null;
        var releaseEvent = WorkflowEventContract.Create(EventName.Create("addressed-observer-release"), EventContractVersion.Initial);
        var child = Workflow.Durable<int>(DefinitionId.Parse("7b0987c7-2eb6-45d9-8b7b-d3db599c0af1"), DefinitionVersion.Initial)
            .Init<int>(value => value).Wait(releaseEvent, _ => CorrelationId.Create("addressed-observer"))
            .End(state => state.Value + 1).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.Parse("c1451ad6-a02d-482b-87ed-8bd138c44f5f"), DefinitionVersion.Initial);
        var node = graph.Node(DagNodeId.Create("waiting"), child.Reference).MapInput(_ => 41);
        var plan = graph.Build();

        IHost Host(bool observer)
        {
            return Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder().ConfigureLogging(logging => logging.ClearProviders()).ConfigureServices(services =>
            {
                if (provider == "postgres") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
                else services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
                var eventPort = services.Single(item => item.ServiceType == typeof(IWorkflowEventStore));
                services.AddSingleton(sp => new DagDiamondEventProbe(
                    (IWorkflowEventStore)eventPort.ImplementationFactory!(sp), sp.GetRequiredService<IWorkflowInboxStore>())
                {
                    SkipObserverMaintenance = observer && recovering,
                    BeforeDagReadAsync = async (id, ct) =>
                    {
                        if (!observer || !waiterContext.Value || id.DagRunId != target) return;
                        var read = Interlocked.Increment(ref waiterReads);
                        if (!recovering && read == 3)
                        {
                            thirdRead.TrySetResult();
                            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(ct);
                        }
                    },
                    AfterSubscribeAsync = (subscription, result, _) =>
                    {
                        if (!observer || subscription.RunId != target) return Task.CompletedTask;
                        Interlocked.Increment(ref waiterSubscribes);
                        if (waiterContext.Value)
                        {
                            Interlocked.CompareExchange(ref watched, subscription, null);
                            subscriptions.Writer.TryWrite((subscription, result));
                        }
                        return Task.CompletedTask;
                    }
                });
                services.AddSingleton<IWorkflowEventStore>(sp => sp.GetRequiredService<DagDiamondEventProbe>());
                if (observer)
                {
                    var outboxPort = services.Single(item => item.ServiceType == typeof(IWorkflowOutboxStore));
                    services.AddSingleton(sp => new ObserverOutbox((IWorkflowOutboxStore)outboxPort.ImplementationFactory!(sp),
                        recovering, () => Volatile.Read(ref watched)));
                    services.AddSingleton<IWorkflowOutboxStore>(sp => sp.GetRequiredService<ObserverOutbox>());
                    if (!recovering) services.AddSingleton<TimeProvider>(clock);
                }
                services.AddOrcaCoreEventReader(releaseEvent);
                services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
                {
                    StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                    ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("dag-addressed-observer"), Pools = [] }
                }).AddWorkflow(child);
                if (observer) services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 1 });
            }).Build();
        }

        using var observer = Host(true);
        var definition = observer.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var probe = observer.Services.GetRequiredService<DagDiamondEventProbe>();
        var outbox = observer.Services.GetRequiredService<ObserverOutbox>();
        Task<DagRunSnapshot> StartMarkedWait(DagRunHandle run)
        {
            waiterContext.Value = true;
            try { return run.WaitForTerminalAsync(token).AsTask(); }
            finally { waiterContext.Value = false; }
        }

        if (!recovering)
        {
            using var worker = Host(false);
            await worker.StartAsync(token);
            await observer.StartAsync(token);
            var run = (await definition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("addressed-observer-crash"), token)).GetHandleOrThrow();
            target = run.RunId.Value;
            var parked = await worker.Services.GetRequiredService<DagDiamondEventProbe>().WaitRegisteredAsync("addressed-observer", token);
            var projection = (await worker.Services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(parked.InstanceId, token)).Value;
            projection.Status.Should().Be(WorkflowInstanceStatus.Waiting);
            projection.ActiveWaits.Should().ContainSingle().Which.WaitId.Should().Be(parked.WaitId);
            var waiting = StartMarkedWait(run);
            var first = await subscriptions.Reader.ReadAsync(token);
            first.Result.Outcome.Should().Be(DagRunSubscribeOutcomeV1.Subscribed);
            first.Subscription.RunId.Should().Be(target);
            first.Subscription.LeaseDuration.Should().Be(TimeSpan.FromSeconds(30));
            (await clock.Arms.Reader.ReadAsync(token)).Should().Be(TimeSpan.FromSeconds(8));
            Volatile.Read(ref waiterReads).Should().Be(2);
            var cursor = first.Subscription.AfterVersion;
            first.Result.CurrentVersion.Should().Be(cursor);
            for (var index = 0; index < 2; index++)
            {
                clock.Advance(TimeSpan.FromSeconds(8));
                var renewed = await subscriptions.Reader.ReadAsync(token);
                renewed.Subscription.Should().Be(first.Subscription);
                renewed.Result.Outcome.Should().Be(DagRunSubscribeOutcomeV1.Subscribed);
                renewed.Result.CurrentVersion.Should().Be(cursor);
                (await clock.Arms.Reader.ReadAsync(token)).Should().Be(TimeSpan.FromSeconds(8));
                Volatile.Read(ref waiterReads).Should().Be(2);
                waiting.IsCompleted.Should().BeFalse();
            }
            Volatile.Read(ref waiterSubscribes).Should().Be(3);
            var inbound = WorkflowInboundEvent.Create(releaseEvent, EventId.Create("addressed-observer-finish"),
                parked.CorrelationId, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(parked.InstanceId));
            (await worker.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token))
                .Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
            await worker.Services.GetRequiredService<DagDiamondEventProbe>().JoinedAsync(target, 0, token);
            var heldMark = await outbox.MarkHeld.Task.WaitAsync(token);
            var notice = heldMark.Write;
            heldMark.Attempt.Should().Be(notice.DispatchAttempt);
            await thirdRead.Task.WaitAsync(token);
            waiting.IsCompleted.Should().BeFalse();
            Volatile.Read(ref waiterReads).Should().Be(3);
            Volatile.Read(ref waiterSubscribes).Should().Be(3);
            notice.DagRunOwner.Should().Be(target);
            notice.RecipientHostId.Should().Be(first.Subscription.RecipientHostId);
            notice.DagRunSubscriptionId.Should().Be(first.Subscription.SubscriptionId);
            notice.DispatchAttempt.Should().Be(1);
            using var payload = JsonDocument.Parse(notice.Payload);
            payload.RootElement.GetProperty("runId").GetGuid().Should().Be(target);
            payload.RootElement.GetProperty("subscriptionId").GetGuid().Should().Be(first.Subscription.SubscriptionId);
            var noticeVersion = payload.RootElement.GetProperty("version").GetInt64();
            var history = await probe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(target), StreamVersion.Empty, token);
            history.Select(record => record.Kind).Should().Equal(DagRunRecordKindV1.Created, DagRunRecordKindV1.InputAdmitted,
                DagRunRecordKindV1.ChildJoined, DagRunRecordKindV1.Terminal);
            history[^1].StreamVersion.Value.Should().Be(noticeVersion);
            var joined = history.Single(record => record.Kind == DagRunRecordKindV1.ChildJoined).ChangedNodes.Single();
            joined.OutputWrite!.Bytes.Should().Equal("42"u8.ToArray());
            (await outbox.GetStateAsync(notice.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Claimed);
            await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(new Seed(Environment.ProcessId, run.RunId,
                parked.InstanceId, notice.OutboxRecordId, notice.DispatchAttempt, first.Subscription.RecipientHostId,
                first.Subscription.SubscriptionId, cursor.Value, noticeVersion, notice.Payload)), token);
            Console.WriteLine($"DAG_RESTART_CUT phase={phase}");
            await Console.Out.FlushAsync(token);
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            return;
        }

        Environment.ProcessId.Should().NotBe(seed!.ProcessId);
        seed.NoticeVersion.Should().BeGreaterThan(seed.Cursor);
        var before = await probe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(seed.RunId.Value), StreamVersion.Empty, token);
        before.Select(record => record.Kind).Should().Equal(DagRunRecordKindV1.Created, DagRunRecordKindV1.InputAdmitted,
            DagRunRecordKindV1.ChildJoined, DagRunRecordKindV1.Terminal);
        before[^1].StreamVersion.Value.Should().Be(seed.NoticeVersion);
        before.Single(record => record.Kind == DagRunRecordKindV1.ChildJoined).ChangedNodes.Single().OutputWrite!.Bytes.Should().Equal("42"u8.ToArray());
        (await outbox.GetStateAsync(seed.Notice, token)).Value.Should().Be(OutboxRecordState.Claimed);
        var reopened = await definition.GetRunAsync(seed.RunId, token);
        await observer.StartAsync(token);
        var bootId = await outbox.BootRecipient.Task.WaitAsync(token);
        bootId.Should().NotBe(seed.Recipient);
        // The previous process claimed for two seconds. The recipient check
        // must run after real expiry, independent of the new caller's clock.
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, token);
        var claim = new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(2))
            { RecipientHostId = bootId, KindSelector = OutboxKindSelector.Including(Ready) };
        var wrongHost = await outbox.Inner.ClaimAsync(claim, token);
        wrongHost.Should().NotContain(write => write.OutboxRecordId == seed.Notice);
        foreach (var unrelated in wrongHost)
            (await outbox.Inner.ReleaseAsync(unrelated.OutboxRecordId, unrelated.DispatchAttempt, token)).Should().BeTrue();
        var originalHost = await outbox.Inner.ClaimAsync(claim with { RecipientHostId = seed.Recipient }, token);
        var reclaimed = originalHost.Should().ContainSingle(write => write.OutboxRecordId == seed.Notice).Subject;
        reclaimed.DispatchAttempt.Should().Be(seed.Attempt + 1);
        reclaimed.RecipientHostId.Should().Be(seed.Recipient);
        reclaimed.DagRunSubscriptionId.Should().Be(seed.Subscription);
        reclaimed.DagRunOwner.Should().Be(seed.RunId.Value);
        reclaimed.Payload.Should().Equal(seed.Payload);
        foreach (var write in originalHost)
            (await outbox.Inner.ReleaseAsync(write.OutboxRecordId, write.DispatchAttempt, token)).Should().BeTrue();
        outbox.ReleaseBoot.TrySetResult();
        var terminal = await StartMarkedWait(reopened);
        terminal.Status.Should().Be(DagRunStatus.Succeeded);
        terminal.Nodes.Should().ContainSingle().Which.ChildInstanceId.Should().Be(seed.ChildId);
        Volatile.Read(ref waiterReads).Should().Be(1);
        Volatile.Read(ref waiterSubscribes).Should().Be(0);
        (await reopened.GetOutputAsync(node, token)).Should().Be(new DagNodeOutputResult<int>.Available(42));
        var after = await probe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(seed.RunId.Value), StreamVersion.Empty, token);
        JsonSerializer.Serialize(after).Should().Be(JsonSerializer.Serialize(before));
        await observer.StopAsync(token);
    }

    private sealed record Seed(int ProcessId, DagRunId RunId, InstanceId ChildId, OutboxRecordId Notice, int Attempt,
        Guid Recipient, Guid Subscription, long Cursor, long NoticeVersion, byte[] Payload);

    private sealed class WaiterClock(AsyncLocal<bool> context) : TimeProvider
    {
        private readonly FakeTimeProvider clock = new();
        internal Channel<TimeSpan> Arms { get; } = Channel.CreateUnbounded<TimeSpan>();
        internal void Advance(TimeSpan by) => clock.Advance(by);
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow();
        public override long GetTimestamp() => TimeProvider.System.GetTimestamp();
        public override long TimestampFrequency => TimeProvider.System.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            if (!context.Value || due != TimeSpan.FromSeconds(8)) return TimeProvider.System.CreateTimer(callback, state, due, period);
            var timer = clock.CreateTimer(callback, state, due, period);
            Arms.Writer.TryWrite(due);
            return timer;
        }
    }

    private sealed class ObserverOutbox(IWorkflowOutboxStore inner, bool recovering, Func<DagRunSubscriptionV1?> watched) : IWorkflowOutboxStore
    {
        private readonly ConcurrentDictionary<OutboxRecordId, OutboxWrite> addressed = new();
        private int bootHeld;
        internal IWorkflowOutboxStore Inner => inner;
        internal TaskCompletionSource<(OutboxWrite Write, int Attempt)> MarkHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<Guid> BootRecipient { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseBoot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<OutboxWrite>> ClaimAsync(int maxCount, CancellationToken token) =>
            throw new InvalidOperationException("The shipped pumps must claim through their lane.");
        public async Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxClaimRequest request, CancellationToken token)
        {
            if (request.KindSelector?.Include?.Contains(Ready) != true) return [];
            if (recovering && request.RecipientHostId is { } recipient && Interlocked.CompareExchange(ref bootHeld, 1, 0) == 0)
            {
                BootRecipient.TrySetResult(recipient);
                await ReleaseBoot.Task.WaitAsync(token);
            }
            var claimed = await inner.ClaimAsync(request with { LeaseDuration = TimeSpan.FromSeconds(2) }, token);
            var sub = watched();
            foreach (var write in claimed.Where(write => sub is not null && write.DagRunOwner == sub.RunId &&
                write.RecipientHostId == sub.RecipientHostId && write.DagRunSubscriptionId == sub.SubscriptionId))
                addressed[write.OutboxRecordId] = write;
            return claimed;
        }
        public async Task<bool> MarkAsync(OutboxRecordId id, int attempt, OutboxRecordState state, CancellationToken token)
        {
            if (!recovering && state == OutboxRecordState.Dispatched && addressed.TryGetValue(id, out var write))
            {
                MarkHeld.TrySetResult((write, attempt));
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
            }
            return await inner.MarkAsync(id, attempt, state, token);
        }
        public Task<Option<OutboxRecordState>> GetStateAsync(OutboxRecordId id, CancellationToken token) => inner.GetStateAsync(id, token);
        public Task<Option<OutboxDispatchSnapshot>> GetDispatchSnapshotAsync(OutboxRecordId id, CancellationToken token) => inner.GetDispatchSnapshotAsync(id, token);
        public Task<bool> MarkPoisonedAsync(OutboxRecordId id, int attempt, string code, string? detail, CancellationToken token) => inner.MarkPoisonedAsync(id, attempt, code, detail, token);
        public Task<bool> ReleaseAsync(OutboxRecordId id, int attempt, CancellationToken token) => inner.ReleaseAsync(id, attempt, token);
    }
}
