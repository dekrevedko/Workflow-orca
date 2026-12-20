using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting.Services;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Hosting.Tests;

[Trait("AC", "AC-668")]
public sealed class ExternalPublicationRecoveryTests
{
    private const string Destination = "billing/invoices";
    private static readonly WorkflowEventContract<int> Contract =
        WorkflowEventContract<int>.Create(EventName.Create("invoice-issued"), new EventContractVersion(2));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void PublicationLimitMustBePositive(int limit) =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddOrcaCoreDurableEngine(Options(limit)));

    [Fact]
    public async Task ManualAndHostedDispatchSharePersistedBudgetAcrossHostRestart()
    {
        using var store = new Store();
        var original = new Sender();
        Guid producer;
        using (var owner = store.Worker(original, limit: 2))
        {
            producer = await PublishAsync(owner);
            original.Send = _ => throw new OperationCanceledException();
            await store.PumpAsync(owner);
            original.Send = _ => throw new IOException("connection interrupted");
            await store.PumpAsync(owner);
            Assert.Empty(await store.OpenAsync());
            Assert.Equal(0, await store.PumpAsync(owner)); // persisted backoff
            Assert.Equal(2, original.Events.Count);
        }

        store.Clock.Advance(TimeSpan.FromSeconds(1));
        var restarted = new Sender { Send = _ => Retryable() };
        using var worker = store.Worker(restarted, limit: 99);
        var service = worker.GetServices<IHostedService>().OfType<OrcaCoreWorkflowEventOutboxPumpHostedService>().Single();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await service.StartAsync(deadline.Token);
        try
        {
            while ((await store.OpenAsync()).Count == 0)
                await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, deadline.Token);
        }
        finally
        {
            await service.StopAsync(Token);
        }

        var failure = Assert.Single(await store.OpenAsync());
        Assert.Equal(2, failure.Failures);
        Assert.Equal(3, failure.Attempts);
        Assert.Equal(0, failure.Generation);
        Assert.Equal(Destination, failure.Destination);
        Assert.Equal(producer, failure.Producer);
        Assert.Equal(2, failure.Version);
        Assert.True(failure.MayHaveSent);
        Assert.Equal(failure.EventId, Assert.Single(restarted.Events).EventId.Value);
        Assert.All(original.Events, e => Assert.Equal(failure.EventId, e.EventId.Value));
        Assert.Equal(0, await store.PumpAsync(worker));
    }

    [Fact]
    public async Task LostAcknowledgementAndDelayedSenderCannotSettleANewGeneration()
    {
        using var store = new Store();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new Sender
        {
            Send = async _ =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(Token);
                return new WorkflowEventDispatchResult.Succeeded();
            }
        };
        using var owner = store.Worker(sender, limit: 1);
        var producer = await PublishAsync(owner);
        var pending = store.PumpAsync(owner);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            store.Clock.Advance(TimeSpan.FromMinutes(2));
            var reclaim = new Sender { Send = _ => Retryable() };
            using var replacement = store.Worker(reclaim);
            await store.PumpAsync(replacement);
            var failed = Assert.Single(await store.OpenAsync());
            Assert.Equal(producer, failed.Producer);
            Assert.Equal(2, failed.Attempts);
            Assert.Equal(1, failed.Failures);
            Assert.True(failed.MayHaveSent);
            Assert.Equal(DeadLetterOutcome.Unsafe, await store.RedriveAsync(failed, evidence: false));
            Assert.Equal(DeadLetterOutcome.Redriven, await store.RedriveAsync(failed));

            var absent = new UnboundSender();
            using var missing = store.Worker(absent);
            Assert.Equal(0, await store.PumpAsync(missing));
            Assert.Empty(absent.Events);
            var other = new Sender { Destination = "wrong/tenant" };
            using var mismatch = store.Worker(other);
            Assert.Equal(0, await store.PumpAsync(mismatch));
            Assert.Empty(other.Events);
            var current = new Sender();
            using var compatible = store.Worker(current);
            Assert.Equal(1, await store.PumpAsync(compatible));
            foreach (var delivery in new[] { sender.Events, reclaim.Events, current.Events })
            {
                var message = Assert.Single(delivery);
                Assert.Equal(failed.EventId, message.EventId.Value);
                Assert.Equal(42, message.GetPayload(Contract));
            }
            Assert.Equal(DeadLetterStatus.Redriven, (await store.Letters.GetAsync(failed.Id, token: Token))!.Status);
        }
        finally
        {
            release.TrySetResult();
            Assert.Equal(0, await pending);
        }
        Assert.Empty(await store.OpenAsync());
        Assert.Equal(0, await store.PumpAsync(owner));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResendRechecksDestinationAndSafetyAfterScheduling(bool expire)
    {
        using var store = new Store();
        var sender = new Sender { Send = _ => Permanent() };
        using var owner = store.Worker(sender);
        await PublishAsync(owner);
        await store.PumpAsync(owner);
        var failed = Assert.Single(await store.OpenAsync());
        Assert.Equal("broker-refusal", failed.Reason);
        Assert.Equal(DeadLetterOutcome.Redriven, await store.RedriveAsync(failed));
        // The worker snapshot was pinned at installation. The live dispatcher must
        // still match it at entry, even when the provider selected that worker.
        if (expire) store.Clock.Advance(TimeSpan.FromMinutes(2));
        else sender.Destination = "replacement/topic";
        await store.PumpAsync(owner);
        Assert.Single(sender.Events);
        var blocked = Assert.Single(await store.OpenAsync());
        Assert.Equal(failed.Generation + 1, blocked.Generation);
        Assert.Equal(failed.DeliveryId, blocked.DeliveryId);
        Assert.Equal(failed.EventId, blocked.EventId);
        Assert.Equal(failed.Destination, blocked.Destination);
        Assert.Equal(expire ? "resend-not-safe" : "changed-destination", blocked.Reason);
        Assert.Equal(0, blocked.Failures);
    }

    [Fact]
    public async Task RedriveRetainsOriginalLimitAndBatchCancellationReleasesWithoutCharging()
    {
        using var store = new Store();
        var original = new Sender { Send = _ => Retryable() };
        using var owner = store.Worker(original, limit: 2);
        await PublishAsync(owner);
        await store.PumpAsync(owner);
        store.Clock.Advance(TimeSpan.FromSeconds(1));
        await store.PumpAsync(owner);
        var initial = Assert.Single(await store.OpenAsync());
        Assert.Equal(2, initial.Failures);
        Assert.Equal(DeadLetterOutcome.Redriven, await store.RedriveAsync(initial));

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var replacement = new Sender
        {
            Send = _ =>
            {
                cancelled.Cancel();
                throw new OperationCanceledException(cancelled.Token);
            }
        };
        using var worker = store.Worker(replacement, limit: 1);
        var pump = WorkflowEventOutboxPump.ForHost(worker, replacement, store.Clock);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump.PumpOnceAsync(
            new OutboxClaimRequest(1, store.Clock.GetUtcNow(), TimeSpan.FromMinutes(1)), cancelled.Token));
        Assert.Empty(await store.OpenAsync());
        replacement.Send = _ => Retryable();
        await store.PumpAsync(worker); // Same logical instant, no lease wait or backoff.
        Assert.Equal(2, replacement.Events.Count);
        Assert.Empty(await store.OpenAsync());
        store.Clock.Advance(TimeSpan.FromSeconds(1));
        await store.PumpAsync(worker);
        var next = Assert.Single(await store.OpenAsync());
        Assert.Equal(1, next.Generation);
        Assert.Equal(2, next.Failures);
        Assert.Equal(5, next.Attempts);
        Assert.True(next.MayHaveSent);
        Assert.Equal(initial.EventId, next.EventId);
        Assert.All(replacement.Events, e => Assert.Equal(initial.EventId, e.EventId.Value));
    }

    [Fact]
    public async Task ReconciliationWithoutDelayedSendDeduplicationAuthorizesOnlyOneSend()
    {
        using var store = new Store { ReconciliationOnly = true };
        var sender = new Sender { Send = _ => Permanent() };
        using var owner = store.Worker(sender);
        await PublishAsync(owner);
        await store.PumpAsync(owner);
        var failed = Assert.Single(await store.OpenAsync());
        Assert.Equal(DeadLetterOutcome.Redriven, await store.RedriveAsync(failed));
        sender.Send = _ => Retryable();
        await store.PumpAsync(owner);
        Assert.Equal(2, sender.Events.Count);
        Assert.Empty(await store.OpenAsync());
        store.Clock.Advance(TimeSpan.FromSeconds(1));
        await store.PumpAsync(owner);
        Assert.Equal(2, sender.Events.Count);
        var blocked = Assert.Single(await store.OpenAsync());
        Assert.Equal(failed.EventId, blocked.EventId);
        Assert.Equal(1, blocked.Generation);
        Assert.Equal(1, blocked.Failures);
        Assert.Equal("resend-not-safe", blocked.Reason);
    }

    [Fact]
    public async Task OrdinaryDispatcherWithoutTrustedDestinationRemainsResolutionOnly()
    {
        using var store = new Store();
        var application = new UnboundSender { Send = _ => Permanent() };
        using var owner = store.Worker(application);
        await PublishAsync(owner);
        await store.PumpAsync(owner);
        var failed = Assert.Single(await store.OpenAsync());
        Assert.True(failed.ClosureOnly);
        Assert.Null(failed.Destination);
        Assert.Equal(DeadLetterOutcome.Ineligible, await store.RedriveAsync(failed));
        Assert.Single(application.Events);
    }

    private static ValueTask<WorkflowEventDispatchResult> Retryable() =>
        ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.RetryableFailure(
            WorkflowEventDispatchFailure.Create("lost-ack")));

    private static ValueTask<WorkflowEventDispatchResult> Permanent() =>
        ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.PermanentFailure(
            WorkflowEventDispatchFailure.Create("broker-refusal")));

    private static DurableEngineHostOptions Options(int limit) => new()
    {
        WorkflowEventFailureLimit = limit,
        StructuredExecution = new StructuredExecutionHostOptions
        {
            MaxConcurrentExecutionPathsPerInstance = 2,
            StepThrottles = []
        },
        ResourcePools = new DurableResourcePoolOptions
        {
            PartitionId = ResourceGovernancePartitionId.Create("dispatch-recovery"),
            Pools = []
        }
    };

    private static async Task<Guid> PublishAsync(ServiceProvider owner)
    {
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(input => input)
            .Publish(Contract, _ => CorrelationId.Create("invoice-42"), s => s.Value)
            .End(s => s.Value).Build();
        var handle = owner.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var invoice = (await handle.StartOrGetAsync(42, StartIdempotencyKey.Create("invoice-42"), Token)).GetHandleOrThrow();
        Assert.Equal(42, await invoice.WaitForOutputAsync(Token));
        return invoice.InstanceId.Value;
    }

    private sealed class Store : IDeadLetterAuthorization, IDisposable
    {
        internal FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        private readonly ServiceProvider root;
        private bool withEvidence;
        internal bool ReconciliationOnly { get; init; }

        internal Store()
        {
            root = new ServiceCollection().AddSingleton<TimeProvider>(Clock)
                .AddSingleton<IDeadLetterAuthorization>(this)
                .AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        }

        public void Dispose() => root.Dispose();

        internal IWorkflowDeadLetterStore Letters => root.GetRequiredService<IWorkflowDeadLetterStore>();

        internal ServiceProvider Worker(IWorkflowEventDispatcher dispatcher, int limit = 5)
        {
            var provider = root.GetRequiredService<IWorkflowEventStore>();
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddOrcaCoreInMemoryDurableProvider();
            services.Replace(ServiceDescriptor.Singleton(provider.GetType(), provider));
            services.AddSingleton(dispatcher);
            services.AddOrcaCoreEventWriter(Contract);
            services.AddOrcaCoreDurableEngine(Options(limit));
            return services.BuildServiceProvider();
        }

        internal Task<int> PumpAsync(ServiceProvider services) =>
            WorkflowEventOutboxPump.ForHost(services, services.GetRequiredService<IWorkflowEventDispatcher>(), Clock)
                .PumpOnceAsync(new OutboxClaimRequest(1, Clock.GetUtcNow(), TimeSpan.FromMinutes(1)), Token);

        internal async Task<IReadOnlyList<DeadLetter>> OpenAsync() =>
            (await Letters.QueryAsync(new DeadLetterQuery(Direction: DeadLetterDirection.Outbox,
                Status: DeadLetterStatus.Open), Token)).Items;

        internal async Task<DeadLetterOutcome> RedriveAsync(DeadLetter failed, bool evidence = true)
        {
            withEvidence = evidence;
            return (await Letters.RedriveAsync(new DeadLetterCommand(Guid.NewGuid(), failed.Store, failed.Id,
                failed.DeliveryId, failed.Generation, failed.Revision, "verified transport receipt"), Token)).Outcome;
        }

        public ValueTask<DeadLetterAccess?> AuthorizeAsync(Guid store, DeadLetterPermission permission, Guid? episodeId,
            CancellationToken token) =>
            ValueTask.FromResult<DeadLetterAccess?>(new(store, "billing-operator", permission,
                withEvidence && episodeId is { } id ? new DeadLetterResendEvidence(id, Destination, "broker-idempotency",
                    Clock.GetUtcNow().AddMinutes(1), !ReconciliationOnly, ReconciliationOnly, ReconciliationOnly) : null));
    }

    private class UnboundSender : IWorkflowEventDispatcher
    {
        internal List<WorkflowOutboundEvent> Events { get; } = [];
        internal Func<WorkflowOutboundEvent, ValueTask<WorkflowEventDispatchResult>> Send { get; set; } =
            _ => ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.Succeeded());

        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent outboundEvent,
            CancellationToken cancellationToken = default)
        {
            Events.Add(outboundEvent);
            return Send(outboundEvent);
        }
    }

    private sealed class Sender : UnboundSender, IDestinationBoundWorkflowEventDispatcher
    {
        public string Destination { get; set; } = ExternalPublicationRecoveryTests.Destination;
    }
}
