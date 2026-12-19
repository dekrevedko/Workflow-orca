using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using OrcaCore.Providers.PostgreSql;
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
            while ((await invoice.GetSnapshotAsync(ct)).ActiveWaits.Count == 0) await Task.Delay(10, ct);
            invoices.Add(invoice);
        }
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
                var snapshot = await invoice.GetSnapshotAsync(ct);
                for (var i = 0; i < 40 && snapshot.Status == WorkflowInstanceStatus.Running; i++)
                {
                    await Task.Delay(25, ct);
                    snapshot = await invoice.GetSnapshotAsync(ct);
                }
                if (snapshot.Status == WorkflowInstanceStatus.Failed)
                    Assert.Equal("WF-WAIT-AMBIGUOUS", snapshot.Failure?.Code);
                else
                    Assert.Equal(shared, Assert.Single(snapshot.ActiveWaits).CorrelationId);
            }
        }
        else
        {
            await Assert.ThrowsAsync<AmbiguousWaitRegistrationException>(async () =>
                await definition.StartOrGetAsync("rejected", rejectedKey, ct));
        }

        using var replacement = postgres ? Worker() : null;
        if (replacement is not null)
        {
            await first.StopAsync(ct);
            await replacement.StartAsync(ct);
        }
        var worker = replacement ?? first;
        var projections = worker.Services.GetRequiredService<IWorkflowProjectionStore>();
        var owner = Assert.Single(await projections.FindActiveWaitsAsync(id, pay.EventName, pay.Version, shared, ct));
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

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
