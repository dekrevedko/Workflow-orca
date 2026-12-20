using System.Collections.Concurrent;
using DotNet.Testcontainers.Builders;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Rebus.Activation;
using Rebus.Config;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class SubscriptionRebusTests
{
    public sealed record Payment(string Invoice, string PaymentId, int Amount);
    public sealed record Delivery(string Id, string Cause, DateTimeOffset OccurredAt, Payment Body);
    private static readonly WorkflowEventContract<Payment> Paid = WorkflowEventContract<Payment>.Create(
        EventName.Create("payment"), new EventContractVersion(2));
    private static readonly WorkflowSubscription<Payment> Interest =
        WorkflowSubscription<Payment>.For(EventName.Create("ledger"), Paid);

    [Fact]
    [Trait("Container", "RabbitMQ")]
    [Trait("AC", "AC-664")]
    public async Task LostTransportAcknowledgementRedeliversOnePayment()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var secret = Guid.NewGuid().ToString("N");
        await using var rabbit = new ContainerBuilder("rabbitmq:4-alpine")
            .WithEnvironment("RABBITMQ_DEFAULT_USER", "invoice")
            .WithEnvironment("RABBITMQ_DEFAULT_PASS", secret)
            .WithPortBinding(5672, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5672))
            .Build();
        await rabbit.StartAsync(token);
        var ledger = new PostOnce();
        var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider();
        services.AddSingleton(ledger);
        services.AddOrcaCoreEventReader(Paid).AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions());
        await using var worker = services.BuildServiceProvider();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Subscribe(Interest, _ => CorrelationId.Create("invoice-7"))
            .Wait(Interest).Then<PostOnce>().Wait(Interest).Then<PostOnce>().End(s => s.Value).Build();
        var handle = worker.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var invoice = (await handle.StartOrGetAsync(0, StartIdempotencyKey.Create("invoice-7"), token)).GetHandleOrThrow();
        var ingress = worker.GetRequiredService<IWorkflowEventIngress>();
        var received = new ConcurrentQueue<WorkflowEventAcceptanceResult>();
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handlers = new BuiltinHandlerActivator();
        handlers.Handle<Delivery>(async message =>
        {
            var inbound = WorkflowInboundEvent<Payment>.Create(Paid, EventId.Create(message.Id),
                CorrelationId.Create(message.Body.Invoice), EventId.Create(message.Cause), message.OccurredAt,
                new WorkflowEventRoute.Subscriptions(), message.Body);
            var response = await ingress.AcceptAsync(inbound, token);
            if (response is not (WorkflowEventAcceptanceResult.Accepted or WorkflowEventAcceptanceResult.Duplicate))
                throw new InvalidOperationException("No acknowledgement before ownership.");
            received.Enqueue(response);
            if (received.Count == 1)
                throw new IOException("Simulated lost transport acknowledgement after durable acceptance.");
            if (message.Id == "event-1") retry.TrySetResult();
            else posted.TrySetResult();
        });
        var endpoint = $"amqp://invoice:{secret}@{rabbit.Hostname}:{rabbit.GetMappedPublicPort(5672)}";
        using var bus = Configure.With(handlers).Transport(t => t.UseRabbitMq(endpoint, "payments"))
            .Options(o => { o.SetNumberOfWorkers(1); o.SetMaxParallelism(1); }).Start();
        var original = new Delivery("event-1", "order-7", DateTimeOffset.UtcNow, new("invoice-7", "receipt-1", 25));
        await bus.SendLocal(original);
        await retry.Task.WaitAsync(token);
        Assert.Single((await invoice.GetSnapshotAsync(token)).ActiveWaits);
        // A second business notification uses a new event ID. The ledger
        // must reconcile by payment identity independently of inbox dedup.
        await bus.SendLocal(original with { Id = "event-2" });
        await posted.Task.WaitAsync(token);
        Assert.Equal(25, await invoice.WaitForOutputAsync(token));
        Assert.Equal(2, ledger.Calls);
        Assert.Single(ledger.Receipts);
        Assert.Collection(received, r => Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(r),
            r => Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(r),
            r => Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(r));
    }

    private sealed class PostOnce : IStep<int>
    {
        internal readonly ConcurrentDictionary<string, int> Receipts = new();
        internal int Calls;
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var body = context.ResumedEvent!.GetPayload(Interest);
            Interlocked.Increment(ref Calls);
            if (Receipts.TryAdd(body.PaymentId, body.Amount))
                context.ReplaceState(context.State + body.Amount);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
