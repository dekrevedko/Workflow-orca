using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class WaitOwnershipTests
{
    [Fact]
    public Task Issue84_ConcurrentInvoicesHaveOnePayee() => ExerciseAsync(true, false);

    [Fact]
    public Task Issue85_RejectedInvoiceCannotSubscribeAfterOwnerCompletes() => ExerciseAsync(false, false);

    [Fact, Trait("Container", "PostgreSql")]
    public Task Issue84_ConcurrentInvoicesHaveOnePayeeAfterRestart() => ExerciseAsync(true, true);

    [Fact, Trait("Container", "PostgreSql")]
    public Task Issue85_RejectedInvoiceRemainsFailedAfterRestart() => ExerciseAsync(false, true);

    private static async Task ExerciseAsync(bool concurrent, bool postgres)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        var ct = deadline.Token;
        await using var db = postgres ? new PostgreSqlBuilder("postgres:17-alpine").Build() : null;
        if (db is not null) await db.StartAsync(ct);
        var id = DefinitionId.New();
        var gate = WorkflowEventContract.Create(EventName.Create("signed"), EventContractVersion.Initial);
        var pay = WorkflowEventContract.Create(EventName.Create("payment"), EventContractVersion.Initial);
        var shared = CorrelationId.Create("shared");
        var start = Workflow.Durable<string>(id, DefinitionVersion.Initial).Init<string>(s => s);
        if (concurrent) start.Wait(gate, s => CorrelationId.Create(s.Value));
        var flow = start.Wait(pay, _ => shared).End(s => s.Value).Build();
        IHost Worker()
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            if (db is null) builder.Services.AddOrcaCoreInMemoryDurableProvider();
            else
            {
                builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
                builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
            }
            builder.Services.AddOrcaCoreEventReader(pay);
            if (concurrent) builder.Services.AddOrcaCoreEventReader(gate);
            builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
            return builder.Build();
        }

        using var first = Worker();
        await first.StartAsync(ct);
        var definition = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var invoices = new List<WorkflowInstanceHandle<string>>();
        var ingress = first.Services.GetRequiredService<IWorkflowEventIngress>();
        for (var i = 0; i < (concurrent ? 8 : 1); i++)
        {
            var invoice = (await definition.StartOrGetAsync($"invoice-{i}", StartIdempotencyKey.Create($"key-{i}"), ct)).GetHandleOrThrow();
            var initial = await DurableObservation.ReadUntilAsync(invoice,
                snapshot => snapshot.Status == WorkflowInstanceStatus.Waiting, ct);
            Assert.Equal(WorkflowInstanceStatus.Waiting, initial.Status);
            var wait = Assert.Single(initial.ActiveWaits);
            Assert.Equal(concurrent ? gate : pay, wait.EventContract);
            Assert.Equal(concurrent ? CorrelationId.Create($"invoice-{i}") : shared, wait.CorrelationId);
            invoices.Add(invoice);
        }
        InstanceId? expectedOwner = null;
        var rejectedKey = StartIdempotencyKey.Create("rejected");
        if (concurrent)
        {
            await Task.WhenAll(invoices.Select(async (invoice, i) =>
            {
                var message = WorkflowInboundEvent.Create(gate, EventId.Create($"gate-{i}"), CorrelationId.Create($"invoice-{i}"),
                    null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(invoice.InstanceId));
                Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(message, ct));
            }));
            foreach (var invoice in invoices)
            {
                // Inbox acceptance can leave the original signed wait visible until the event is consumed.
                var snapshot = await DurableObservation.ReadUntilAsync(invoice,
                    s => s.Status == WorkflowInstanceStatus.Waiting && s.ActiveWaits.Any(w => pay.Equals(w.EventContract)), ct);
                if (snapshot.Status == WorkflowInstanceStatus.Failed)
                {
                    Assert.Equal("WF-WAIT-AMBIGUOUS", snapshot.Failure?.Code);
                    continue;
                }

                Assert.Equal(WorkflowInstanceStatus.Waiting, snapshot.Status);
                var wait = Assert.Single(snapshot.ActiveWaits);
                Assert.Equal(pay, wait.EventContract);
                Assert.Equal(shared, wait.CorrelationId);
                Assert.Null(expectedOwner);
                expectedOwner = invoice.InstanceId;
            }
        }
        else
        {
            expectedOwner = Assert.Single(invoices).InstanceId;
            await Assert.ThrowsAsync<AmbiguousWaitRegistrationException>(async () =>
                await definition.StartOrGetAsync("rejected", rejectedKey, ct));
        }

        Assert.NotNull(expectedOwner);
        using var replacement = postgres ? Worker() : null;
        if (replacement is not null)
        {
            await first.StopAsync(ct);
            await replacement.StartAsync(ct);
        }
        var worker = replacement ?? first;
        var projections = worker.Services.GetRequiredService<IWorkflowProjectionStore>();
        var owner = Assert.Single(await projections.FindActiveWaitsAsync(id, pay.EventName, pay.Version, shared, ct));
        Assert.Equal(expectedOwner, owner.InstanceId);
        ingress = worker.Services.GetRequiredService<IWorkflowEventIngress>();
        definition = worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        WorkflowInboundEvent Payment(string value) => WorkflowInboundEvent.Create(pay, EventId.Create(value),
            shared, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Correlation(id));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(Payment("first"), ct));
        var winner = await definition.GetInstanceAsync(owner.InstanceId, ct);
        Assert.StartsWith("invoice-", await winner.WaitForOutputAsync(ct));
        Assert.Empty(await projections.FindActiveWaitsAsync(id, pay.EventName, pay.Version, shared, ct));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(Payment("second"), ct));
        var inbox = worker.Services.GetRequiredService<IWorkflowInboxStore>();
        Assert.Equal(InboxRecordState.Received, (await inbox.GetByEventIdAsync(EventId.Create("second"), ct)).Value.State);
        if (!concurrent)
        {
            var replay = (await definition.StartOrGetAsync("rejected", rejectedKey, ct)).GetHandleOrThrow();
            var snapshot = await replay.GetSnapshotAsync(ct);
            Assert.Equal(WorkflowInstanceStatus.Failed, snapshot.Status);
            Assert.Equal("WF-WAIT-AMBIGUOUS", snapshot.Failure?.Code);
            Assert.Empty(snapshot.ActiveWaits);
        }
        await worker.StopAsync(ct);
    }

    private static readonly WorkflowEventContract ReleaseGate =
        WorkflowEventContract.Create(EventName.Create("release"), EventContractVersion.Initial);
    private static readonly WorkflowEventContract Recall =
        WorkflowEventContract.Create(EventName.Create("recall"), EventContractVersion.Initial);

    [Fact]
    public async Task Issue120_BoundFanoutCopiesSurviveLaterExclusiveWait()
    {
        using var stores = DurableTestHosts.CreateSharedInMemoryStores();
        using var provider = DurableTestHosts.BuildInMemory(stores, ReleaseGate, Recall);
        await CheckFanoutAsync(provider);
    }

    [Fact, Trait("Container", "PostgreSql")]
    public async Task Issue120_PostgreSqlFanoutDoesNotCompeteWithNewSubscriber()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        builder.Services.AddOrcaCoreEventReader(ReleaseGate).AddOrcaCoreEventReader(Recall);
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions());
        using var host = builder.Build();
        await host.StartAsync(ct);
        await CheckFanoutAsync(host.Services);
        await host.StopAsync(ct);
    }

    private static async Task CheckFanoutAsync(IServiceProvider provider)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var shared = CorrelationId.Create("lot");
        var id = DefinitionId.New();
        var flow = Workflow.Durable<string>(id, DefinitionVersion.Initial)
            .Init<string>(s => s).Wait(ReleaseGate, s => CorrelationId.Create(s.Value)).Wait(Recall, _ => shared)
            .End(s => s.Value).Build();
        var definition = provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var ingress = provider.GetRequiredService<IWorkflowEventIngress>();
        var inbox = provider.GetRequiredService<IWorkflowInboxStore>();
        async Task<WorkflowInstanceHandle<string>> Start(string name) =>
            (await definition.StartOrGetAsync(name, StartIdempotencyKey.Create(name), ct)).GetHandleOrThrow();
        async Task Release(WorkflowInstanceHandle<string> target, string name)
        {
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(WorkflowInboundEvent.Create(
                ReleaseGate, EventId.Create("open-" + name), CorrelationId.Create(name), null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(target.InstanceId)), ct));
        }

        var a = await Start("a");
        var b = await Start("b");
        var eventId = EventId.Create("recall-1");
        var broadcast = WorkflowInboundEvent.Create(Recall, eventId, shared, null, DateTimeOffset.UtcNow,
            new WorkflowEventRoute.DefinitionFanout(id));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(broadcast, ct));
        var later = await Start("later");
        await Release(later, "later");
        while (!(await later.GetSnapshotAsync(ct)).ActiveWaits.Any(w => shared.Equals(w.CorrelationId)))
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, ct);
        await Task.WhenAll(Release(a, "a"), Release(b, "b"));
        Assert.Equal("a", await a.WaitForOutputAsync(ct));
        Assert.Equal("b", await b.WaitForOutputAsync(ct));
        Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(broadcast, ct));
        var targets = await inbox.ListDefinitionFanoutTargetsAsync(eventId, ct);
        Assert.Equal(2, targets.Count);
        Assert.All(targets, t => Assert.Equal(InboxRecordState.Applied, t.State));
        Assert.DoesNotContain(targets, t => later.InstanceId.Equals(t.InstanceId));
        Assert.Equal(shared, Assert.Single((await later.GetSnapshotAsync(ct)).ActiveWaits).CorrelationId);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(WorkflowInboundEvent.Create(
            Recall, EventId.Create("recall-2"), shared, null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Correlation(id)), ct));
        Assert.Equal("later", await later.WaitForOutputAsync(ct));
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
