using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class TypedSubscriptionRecoveryTests
{
    private static readonly WorkflowEventContract<int> Credit =
        WorkflowEventContract<int>.Create(EventName.Create("credit"), EventContractVersion.Initial);
    private static readonly WorkflowEventContract<string> Note =
        WorkflowEventContract<string>.Create(EventName.Create("note"), new EventContractVersion(2));
    private static readonly WorkflowSubscription<object> Family =
        WorkflowSubscription<object>.For(EventName.Create("ledger"), Credit).Or(Note);
    private static readonly CorrelationId Key = CorrelationId.Create("account-1");

    [Fact]
    [Trait("AC", "AC-662")]
    public async Task RolloverAndColdReplacementRetainInitialKeyAndOnlyTheWinningMember()
    {
        using var limit = Deadline();
        var token = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(token);
        var calls = 0;
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n)
            .Subscribe(Family, state =>
            {
                Interlocked.Increment(ref calls);
                return CorrelationId.Create($"account-{state.Value}");
            })
            .Wait(Family).If(_ => true, b => b.Then<Apply>()).Then<Following>()
            .ContinueAsNew(state => state.Value + 1).Build();
        using var first = Worker(db, flow);
        await first.StartAsync(token);
        var original = (await Handle(first, flow).StartOrGetAsync(1, StartIdempotencyKey.Create("ledger"), token)).GetHandleOrThrow();
        var wait = await Parked(original, null, token);
        Assert.Equal(Key, wait.CorrelationId);
        Assert.Equal(Family.Name, wait.SubscriptionName);
        Assert.Null(wait.EventContract);
        Assert.Equal([Credit, Note], wait.SubscriptionContracts);
        var firstEvent = Message("rollover", new WorkflowEventRoute.Subscriptions());
        await Accept(first, firstEvent, token);
        var next = await Parked(original, wait.WaitId, token);
        Assert.Equal(Key, next.CorrelationId);
        Assert.Equal(2, await original.GetStateAsync<int>(token));
        await first.StopAsync(token);

        using var second = Worker(db, flow);
        await second.StartAsync(token);
        var restored = await Handle(second, flow).GetInstanceAsync(original.InstanceId, token);
        var current = await Parked(restored, null, token);
        Assert.Equal(next.WaitId, current.WaitId);
        Assert.Equal(Key, current.CorrelationId);
        await Duplicate(second, firstEvent, token);
        var payment = WorkflowInboundEvent<int>.Create(Credit, EventId.Create("after"), Key, EventId.Create("cause"),
            DateTimeOffset.UnixEpoch, new WorkflowEventRoute.Subscriptions(), 2);
        await Accept(second, payment, token);
        var third = await Parked(restored, current.WaitId, token);
        Assert.Equal(Key, third.CorrelationId);
        Assert.Equal(3, await restored.GetStateAsync<int>(token));
        Assert.Equal(1, calls);
        var history = await second.Services.GetRequiredService<IWorkflowEventStore>()
            .LoadTailAsync(new(original.InstanceId), StreamVersion.Empty, token);
        Assert.Equal(2, history.OfType<WorkflowContinuedAsNewEvent>().Count());
        Assert.Equal(2, history.OfType<WorkflowResumeConsumedEvent>().Count());
        Assert.Equal([firstEvent.EventId, payment.EventId], history.OfType<WorkflowWaitMatchedEvent>().Select(e => e.MatchedEventId));
        await second.StopAsync(token);
    }

    [Fact]
    [Trait("AC", "AC-663")]
    public async Task UnfilteredFamilyTimeoutAfterReplacementKeepsTheOriginalOccurrenceLocation()
    {
        using var limit = Deadline();
        var token = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(token);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n)
            .Subscribe(Family).Wait(Family, TimeSpan.FromSeconds(4)).End().Build();
        using var first = Worker(db, flow);
        await first.StartAsync(token);
        var instance = (await Handle(first, flow).StartOrGetAsync(1, StartIdempotencyKey.Create("timer"), token)).GetHandleOrThrow();
        var wait = await Parked(instance, null, token);
        Assert.Null(wait.EventContract);
        Assert.Null(wait.CorrelationId);
        Assert.NotNull(wait.Deadline);
        await first.StopAsync(token);
        using var second = Worker(db, flow);
        await second.StartAsync(token);
        var restored = await Handle(second, flow).GetInstanceAsync(instance.InstanceId, token);
        var end = await Terminal(restored, token);
        Assert.Equal(WorkflowInstanceStatus.Failed, end.Status);
        Assert.Equal("WF-WAIT-TIMEOUT", end.Failure?.Code);
        Assert.Equal(wait.AuthoredLocation.Value, end.Failure?.AuthoredLocation.Value);
        Assert.Empty(end.ActiveWaits);
        await second.StopAsync(token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-660")]
    public async Task PreInitSharedBroadcastExcludesTheTargetWhileDefinitionFanoutPreservesItsCopy(bool fail)
    {
        using var limit = Deadline();
        var token = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(token);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n)
            .Subscribe(Family, _ =>
            {
                entered.TrySetResult();
                release.Wait(token);
                if (fail) throw new InvalidOperationException("selector failed");
                return Key;
            }).Wait(Family).Then<Apply>().End().Build();
        using var first = Worker(db, flow);
        await first.StartAsync(token);
        var submitted = Task.Run(async () => (await Handle(first, flow).StartOrGetAsync(1,
            StartIdempotencyKey.Create("before-init"), token)).GetHandleOrThrow(), token);
        var shared = Message("early-shared", new WorkflowEventRoute.Subscriptions());
        var fanout = Message("early-fanout", new WorkflowEventRoute.DefinitionFanout(flow.DefinitionId));
        try
        {
            await entered.Task.WaitAsync(token);
            await Accept(first, shared, token);
            await Accept(first, fanout, token);
        }
        finally { release.Set(); }
        var instance = await submitted;
        var snapshot = await Terminal(instance, token);
        Assert.Equal(fail ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.Completed, snapshot.Status);
        Assert.Empty(snapshot.ActiveWaits);
        await Duplicate(first, shared, token);
        await Duplicate(first, fanout, token);
        var history = await first.Services.GetRequiredService<IWorkflowEventStore>()
            .LoadTailAsync(new(instance.InstanceId), StreamVersion.Empty, token);
        Assert.Single(history.OfType<WorkflowStartedEvent>());
        if (fail)
        {
            Assert.Empty(history.OfType<WorkflowWaitRegisteredEvent>());
            Assert.Empty(history.OfType<WorkflowWaitMatchedEvent>());
        }
        else Assert.Equal(fanout.EventId, Assert.Single(history.OfType<WorkflowWaitMatchedEvent>()).MatchedEventId);
        await first.StopAsync(token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-660")]
    public async Task ReplacementRecoversAnAbandonedStartBeforeOrAfterSubscriptionActivation(bool beforeActivation)
    {
        using var limit = Deadline();
        var token = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var calls = 0;
        var key = StartIdempotencyKey.Create("abandoned");
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n)
            .Subscribe(Family, _ =>
            {
                if (Interlocked.Increment(ref calls) == 1 && beforeActivation) stop.Cancel();
                return Key;
            }).Wait(Family).Then<Apply>().End().Build();
        InstanceId id;
        using (var first = Worker(db, flow))
        {
            // Initialize PostgreSQL alone. No worker pump can repair the interrupted drive.
            await first.Services.GetServices<IHostedService>().Single(service =>
                service.GetType().Assembly == typeof(PostgreSqlDurableProviderOptions).Assembly).StartAsync(token);
            var handle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
            if (beforeActivation)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                    await handle.StartOrGetAsync(1, key, stop.Token));
            else _ = (await handle.StartOrGetAsync(1, key, token)).GetHandleOrThrow();
            var start = await first.Services.GetRequiredService<IWorkflowStartIdempotencyStore>().GetStartedAsync(key.Value, token);
            id = start.Value.InstanceId;
            var checkpoint = await first.Services.GetRequiredService<IWorkflowEventStore>().LoadCheckpointAsync(id, token);
            Assert.Equal(!beforeActivation, checkpoint.HasValue);
            Assert.Equal(1, calls);
        }

        using var replacement = Worker(db, flow);
        await replacement.StartAsync(token);
        var restored = await Handle(replacement, flow).GetInstanceAsync(id, token);
        Assert.Equal(Key, (await Parked(restored, null, token)).CorrelationId);
        await Accept(replacement, Message("restored", new WorkflowEventRoute.Subscriptions()), token);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await Terminal(restored, token)).Status);
        Assert.Equal(beforeActivation ? 2 : 1, calls);
        var history = await replacement.Services.GetRequiredService<IWorkflowEventStore>()
            .LoadTailAsync(new(id), StreamVersion.Empty, token);
        Assert.Single(history.OfType<WorkflowStartedEvent>());
        Assert.Single(history.OfType<WorkflowWaitMatchedEvent>());
        Assert.Single(history.OfType<WorkflowResumeConsumedEvent>());
        await replacement.StopAsync(token);
    }

    private static async Task<ActiveWaitSnapshot> Parked(WorkflowInstanceHandle instance, WaitId? previous, CancellationToken token)
    {
        while (true)
        {
            var snapshot = await instance.GetSnapshotAsync(token);
            Assert.Null(snapshot.Failure);
            if (snapshot.ActiveWaits.SingleOrDefault() is { } wait && !wait.WaitId.Equals(previous)) return wait;
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
        }
    }

    private static async Task<WorkflowInstanceSnapshot> Terminal(WorkflowInstanceHandle instance, CancellationToken token)
    {
        while (true)
        {
            var snapshot = await instance.GetSnapshotAsync(token);
            if (snapshot.Status is WorkflowInstanceStatus.Failed or WorkflowInstanceStatus.Completed) return snapshot;
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, token);
        }
    }

    private static CancellationTokenSource Deadline()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(50));
        return source;
    }

    private static WorkflowInboundEvent<string> Message(string id, WorkflowEventRoute route) =>
        WorkflowInboundEvent<string>.Create(Note, EventId.Create(id), Key, EventId.Create("cause"),
            DateTimeOffset.UnixEpoch, route, "posted");

    private static async Task Accept(IHost worker, WorkflowInboundEvent<string> message, CancellationToken token) =>
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await worker.Services
            .GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token));

    private static async Task Accept(IHost worker, WorkflowInboundEvent<int> message, CancellationToken token) =>
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await worker.Services
            .GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token));

    private static async Task Duplicate(IHost worker, WorkflowInboundEvent<string> message, CancellationToken token) =>
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await worker.Services
            .GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token));

    private static DurableDefinitionHandle<int> Handle(IHost worker, DurableWorkflowDefinition<int> flow) =>
        worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);

    private static IHost Worker(PostgreSqlContainer db, DurableWorkflowDefinition<int> flow)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddTransient<Apply>().AddTransient<Following>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        builder.Services.AddOrcaCoreEventReader(Credit).AddOrcaCoreEventReader(Note);
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
        return builder.Build();
    }

    private sealed class Apply : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var envelope = Assert.IsType<EventEnvelope>(context.ResumedEvent);
            Assert.Equal(EventId.Create("cause"), envelope.CausationEventId);
            Assert.Equal(Key, envelope.CorrelationId);
            if (context.State == 1)
            {
                Assert.Equal("posted", envelope.GetPayload(Family));
                Assert.Equal("posted", envelope.GetPayload(Note));
            }
            else
            {
                Assert.Equal(2, envelope.GetPayload(Family));
                Assert.Equal(2, envelope.GetPayload(Credit));
            }
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Following : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Assert.Null(context.ResumedEvent);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
