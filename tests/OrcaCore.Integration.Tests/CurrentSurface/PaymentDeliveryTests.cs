using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class PaymentDeliveryTests
{
    private static readonly ResourcePoolName Pool = ResourcePoolName.Create("posting");
    private static readonly CorrelationId Invoice = CorrelationId.Create("invoice-1");
    private static readonly WorkflowEventContract<int> Paid =
        WorkflowEventContract<int>.Create(EventName.Create("payment"), EventContractVersion.Initial);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Issue80_PaymentSurvivesImmediateAndQueuedGrant(bool queued) =>
        PayAsync(publish: false, queued);

    [Fact]
    public Task Issue81_PaymentSurvivesAcknowledgementAndRestart() =>
        PayAsync(publish: true, queued: false);

    private static async Task PayAsync(bool publish, bool queued)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var sink = new Sink();
        var ack = WorkflowEventContract.Create(EventName.Create("payment-received"), EventContractVersion.Initial);
        var free = WorkflowEventContract.Create(EventName.Create("release"), EventContractVersion.Initial);
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool));
        var hold = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n)
            .AcquireResources(request, scope => scope.Wait(free, _ => Invoice)).End().Build();
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(balance => balance).Wait(Paid, _ => Invoice);
        var post = publish
            ? start.Publish(ack, _ => Invoice).Delay(TimeSpan.FromSeconds(10)).Then<PostPayment>()
            : start.AcquireResources(request, scope => scope.Then<PostPayment>());
        var flow = post.Then<CheckConsumed>().End(s => s.Value).Build();
        var occurred = DateTimeOffset.Parse("2026-12-16T00:00:00Z");
        var cause = EventId.Create("origin");
        var paymentId = EventId.Create("payment-1");
        IHost Worker()
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>()
                .AddSingleton<IWorkflowEventDispatcher>(sink)
                .AddSingleton(new PostPayment(!publish, paymentId, cause, occurred))
                .AddTransient<CheckConsumed>();
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
            builder.Services.AddOrcaCoreEventWriter(ack).AddOrcaCoreEventReader(free);
            builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new()
                {
                    PartitionId = ResourceGovernancePartitionId.Create("payments"),
                    Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromMinutes(5))]
                }
            }).AddWorkflow(flow).AddWorkflow(hold);
            return builder.Build();
        }

        using var first = Worker();
        await first.StartAsync(ct);
        var registry = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var holder = queued ? (await registry.GetRequiredHandle(hold.Reference)
            .StartOrGetAsync(0, StartIdempotencyKey.Create("block"), ct)).GetHandleOrThrow() : null;
        if (holder is not null)
            while ((await holder.GetSnapshotAsync(ct)).ActiveWaits.Count != 1) await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        var invoice = (await registry.GetRequiredHandle(flow.Reference)
            .StartOrGetAsync(10000, StartIdempotencyKey.Create("invoice"), ct)).GetHandleOrThrow();
        while ((await invoice.GetSnapshotAsync(ct)).ActiveWaits.Count != 1) await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        var payment = WorkflowInboundEvent<int>.Create(Paid, paymentId, Invoice, cause, occurred,
            new WorkflowEventRoute.Direct(invoice.InstanceId), 2500);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
            await first.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(payment, ct));
        if (queued)
        {
            var pools = first.Services.GetRequiredService<IDurableResourcePoolManagement>();
            while ((await pools.GetAsync(Pool, ct)).QueuedRequestCount != 1) await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
        }
        if (publish)
        {
            while (sink.Messages.IsEmpty) await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
            Assert.Equal(paymentId, Assert.Single(sink.Messages.Values).CausationEventId);
            Assert.Equal(10000, await invoice.GetStateAsync<int>(ct));
        }
        if (!queued && !publish) Assert.Equal(7500, await invoice.WaitForOutputAsync(ct));
        await first.StopAsync(ct);

        using var second = Worker();
        await second.StartAsync(ct);
        var ingress = second.Services.GetRequiredService<IWorkflowEventIngress>();
        if (holder is not null)
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(
                WorkflowInboundEvent.Create(free, EventId.Create("free"), Invoice, null, DateTimeOffset.UtcNow,
                    new WorkflowEventRoute.Direct(holder.InstanceId)), ct));
        var resumed = await second.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(flow.Reference).GetInstanceAsync(invoice.InstanceId, ct);
        Assert.Equal(7500, await resumed.WaitForOutputAsync(ct));
        Assert.Equal(7500, await resumed.GetStateAsync<int>(ct));
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(payment, ct));
        var pool = await second.Services.GetRequiredService<IDurableResourcePoolManagement>().GetAsync(Pool, ct);
        Assert.Equal(0, pool.ReservedUnits);
        Assert.Equal(0, pool.QueuedRequestCount);
        await second.StopAsync(ct);
        Assert.Equal(publish ? 1 : 0, sink.Messages.Count);
    }

    private sealed class PostPayment(bool leased, EventId id, EventId cause, DateTimeOffset occurred) : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var payment = context.ResumedEvent ?? throw new InvalidOperationException("Missing payment.");
            Assert.Equal(leased, context.ResourceLease is not null);
            Assert.Equal(id, payment.EventId);
            Assert.Equal(cause, payment.CausationEventId);
            Assert.Equal(occurred, payment.OccurredAt);
            context.ReplaceState(context.State - payment.GetPayload(Paid));
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class CheckConsumed : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Assert.Null(context.ResumedEvent);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Sink : IWorkflowEventDispatcher
    {
        public ConcurrentDictionary<string, WorkflowOutboundEvent> Messages { get; } = new();

        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
        {
            Messages.TryAdd(message.EventId.Value, message);
            return ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.Succeeded());
        }
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
