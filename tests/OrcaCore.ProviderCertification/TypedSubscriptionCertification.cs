using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class TypedSubscriptionTests
{
    [Fact]
    [Trait("AC", "AC-661")]
    public async Task ReservationsExpireAndReturnedPayloadsAreDetached()
    {
        var token = TestContext.Current.CancellationToken;
        await using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var inbox = provider.GetRequiredService<IWorkflowInboxStore>();
        await PostgreSqlSubscriptionCertification.VerifyReservationReleaseAsync(
            provider.GetRequiredService<IWorkflowEventStore>(), inbox, token);
        var key = EventId.Create("combined-via-public-store");
        var root = (await inbox.GetByEventIdAsync(key, token)).Value;
        var target = Assert.Single(await inbox.ListDefinitionFanoutTargetsAsync(key, token));
        root.Envelope!.Payload![0] = 0;
        target.Envelope!.Payload![0] = 0;
        var query = new InboxMatchRequest(target.InstanceId!, target.Route!.DefinitionId!, target.Route.EventName.Value);
        var original = (await inbox.GetMatchSnapshotAsync(query, token)).PendingEvent!;
        original.Envelope!.Payload![0] = 0;
        Assert.Equal("42"u8.ToArray(), (await inbox.GetMatchSnapshotAsync(query, token)).PendingEvent!.Envelope!.Payload);
        Assert.Equal("42"u8.ToArray(), (await inbox.GetByEventIdAsync(key, token)).Value.Envelope!.Payload);
        Assert.Equal("42"u8.ToArray(), Assert.Single(await inbox.ListDefinitionFanoutTargetsAsync(key, token)).Envelope!.Payload);
        var empty = EventId.Create("early-0");
        await inbox.MarkPoisonedAsync(empty, InboxRecordState.Received, "inert", null, token);
        await inbox.RecordHandoffFailureAsync(empty, InboxRecordState.Received, 0, 1,
            DateTimeOffset.UtcNow, "inert", null, token);
        Assert.Equal(1, (await inbox.GetByEventIdAsync(empty, token)).Value.Revision);
    }

    [Fact]
    [Trait("AC", "AC-661")]
    public async Task FullTargetAndFanoutAreAtomic()
    {
        await using var provider = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        await PostgreSqlSubscriptionCertification.LimitsAsync(provider.GetRequiredService<IWorkflowEventStore>(),
            provider.GetRequiredService<IWorkflowInboxStore>(), TestContext.Current.TestOutputHelper!.WriteLine,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-660")]
    [Trait("AC", "AC-663")]
    public Task FourParkedObserversAndOneEarlyReply() =>
        TypedSubscriptionCertification.VerifyAsync(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), null);

}

public static class TypedSubscriptionCertification
{
    public interface IInvoiceEvent { int Amount { get; } }
    public sealed record Payment(int Amount) : IInvoiceEvent;
    public sealed record Reversal(int Amount) : IInvoiceEvent;
    private static readonly WorkflowEventContract<Payment> Paid = WorkflowEventContract<Payment>.Create(
        EventName.Create("paid"), EventContractVersion.Initial);
    private static readonly WorkflowEventContract<Reversal> Reversed = WorkflowEventContract<Reversal>.Create(
        EventName.Create("cancelled"), new EventContractVersion(2));
    private static readonly WorkflowSubscription<IInvoiceEvent> Family =
        WorkflowSubscription<IInvoiceEvent>.For(EventName.Create("audit"), Paid).Or(Reversed);

    public static async Task VerifyAsync(IServiceCollection services, Type? providerType)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        services.AddTransient<ReadPayment>().AddTransient<CheckConsumed>();
        services.AddOrcaCoreEventReader(Paid).AddOrcaCoreEventReader(Reversed);
        services.AddOrcaCoreDurableEngine(Options());
        await using var provider = services.BuildServiceProvider();
        if (providerType is not null)
            await provider.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly).StartAsync(token);
        var registry = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
        var inbox = provider.GetRequiredService<IWorkflowInboxStore>();
        var ingress = provider.GetRequiredService<IWorkflowEventIngress>();
        var invoice = DefinitionId.New();
        var observers = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(amount => amount).Subscribe(Family).Wait(Family, TimeSpan.FromHours(1))
            .Then<ReadPayment>().Then<CheckConsumed>().End(s => s.Value).Build();
        var audit = registry.Register(observers).GetHandleOrThrow();
        async Task<WorkflowInstanceHandle<int>> Start(int index) =>
            (await audit.StartOrGetAsync(index, StartIdempotencyKey.Create($"observer-{index}"), token)).GetHandleOrThrow();
        var parked = new List<WorkflowInstanceHandle<int>>();
        for (var i = 0; i < 4; i++)
        {
            var item = await Start(i);
            var state = await item.GetSnapshotAsync(token);
            var wait = Assert.Single(state.ActiveWaits);
            Assert.Null(wait.EventContract);
            Assert.Null(wait.CorrelationId);
            Assert.Equal(Family.Name, wait.SubscriptionName);
            Assert.Equal(2, wait.SubscriptionContracts.Count);
            Assert.NotNull(wait.Deadline);
            parked.Add(item);
        }

        var id = EventId.Create("payment-7");
        var cause = EventId.Create("invoice-created");
        var correlation = CorrelationId.Create("invoice.7");
        var at = DateTimeOffset.UtcNow;
        WorkflowInboundEvent<Payment> Message(int value) => WorkflowInboundEvent<Payment>.Create(Paid,
            id, correlation, cause, at, new WorkflowEventRoute.Subscriptions(invoice), new(value));
        var watch = Stopwatch.StartNew();
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(Message(19), token));
        TestContext.Current.TestOutputHelper!.WriteLine($"Four targets and pending reply, inline turn elapsed {watch.Elapsed.TotalMilliseconds:F2} ms");
        var late = await Start(4);
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(Message(19), token));
        Assert.IsType<WorkflowEventAcceptanceRejection.EventConflict>(
            Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(await ingress.AcceptAsync(Message(20), token)).Reason);
        var root = (await inbox.GetByEventIdAsync(id, token)).Value;
        Assert.Null(root.InstanceId);
        Assert.Equal(InboxRecordState.Received, root.State);
        var copies = await inbox.ListDefinitionFanoutTargetsAsync(id, token);
        Assert.Equal(4, copies.Count);
        Assert.Equal(5, copies.Append(root).Select(r => r.AcceptanceSequence).Distinct().Count());
        Assert.All(copies, copy =>
        {
            Assert.Equal(InboxRecordState.Applied, copy.State);
            Assert.NotNull(copy.MatchedWaitId);
            Assert.NotNull(copy.BindingDigest);
        });
        for (var i = 0; i < parked.Count; i++)
        {
            Assert.Empty((await parked[i].GetSnapshotAsync(token)).ActiveWaits);
            Assert.Equal(19 + i, await parked[i].WaitForOutputAsync(token));
        }
        Assert.Single((await late.GetSnapshotAsync(token)).ActiveWaits);

        var payments = registry.Register(Workflow.Durable<int>(invoice, DefinitionVersion.Initial)
            .Init<int>(v => v).Wait(Paid, _ => correlation).End(s => s.Value).Build()).GetHandleOrThrow();
        var paid = (await payments.StartOrGetAsync(37, StartIdempotencyKey.Create("invoice"), token)).GetHandleOrThrow();
        Assert.Equal(37, await paid.WaitForOutputAsync(token));
        var applied = (await inbox.GetByEventIdAsync(id, token)).Value;
        Assert.Equal(root.AcceptanceSequence, applied.AcceptanceSequence);
        Assert.Equal(paid.InstanceId, applied.InstanceId);
        Assert.Equal(InboxRecordState.Applied, applied.State);

        var reversal = WorkflowInboundEvent<Reversal>.Create(Reversed, EventId.Create("reversal-1"),
            CorrelationId.Create("another"), null, at, new WorkflowEventRoute.Subscriptions(), new(11));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(reversal, token));
        Assert.Equal(-7, await late.WaitForOutputAsync(token));
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(Message(19), token));
        var empty = WorkflowInboundEvent<Payment>.Create(Paid, EventId.Create("empty"), correlation, null, at,
            new WorkflowEventRoute.Subscriptions(), new(19));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(empty, token));
        Assert.Empty(await inbox.ListDefinitionFanoutTargetsAsync(empty.EventId, token));
        Assert.Empty(await inbox.ListReceivedAsync(0, 100, token));
    }

    internal static DurableEngineHostOptions Options() => new()
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
        ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("invoices"), Pools = [] }
    };

    private sealed class CheckConsumed : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Assert.Null(context.ResumedEvent);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class ReadPayment : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var message = context.ResumedEvent!;
            var selected = message.GetPayload(Family);
            var wrong = WorkflowSubscription<IInvoiceEvent>.For(Family.Name, Paid);
            Assert.Throws<ArgumentException>(() => message.GetPayload(wrong));
            if (selected is Payment payment)
            {
                Assert.Equal(payment, message.GetPayload(Paid));
                Assert.Equal("invoice-created", message.CausationEventId!.Value);
                context.ReplaceState(context.State + payment.Amount);
            }
            else context.ReplaceState(context.State - message.GetPayload(Reversed).Amount);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
