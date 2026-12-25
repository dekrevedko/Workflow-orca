using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.TestSupport;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class PostgreSqlOwnershipTests
{
    private static readonly WorkflowEventContract Pay =
        WorkflowEventContract.Create(EventName.Create("payment"), EventContractVersion.Initial);

    [Fact]
    public async Task Issue87_FreshAndWarmWorkersConvergeOnOneJournal()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).End(s => s.Value).Build();
        for (var pass = 0; pass < 2; pass++)
        {
            using var a = Worker(db, flow);
            using var b = Worker(db, flow);
            using var c = Worker(db, flow);
            var workers = new[] { a, b, c };
            await Task.WhenAll(workers.Select(w => w.StartAsync(ct)));
            await using var connection = new NpgsqlConnection(db.GetConnectionString());
            await connection.OpenAsync(ct);
            await using var check = new NpgsqlCommand(
                "select string_agg(migration_id, ',' order by migration_id) from orcacore_schema_migrations", connection);
            Assert.Equal("001_initial", await check.ExecuteScalarAsync(ct));
            foreach (var worker in workers)
            {
                var handle = worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
                var started = await handle.StartOrGetAsync(45, StartIdempotencyKey.Create($"batch-{pass}"), ct);
                Assert.Equal(45, await started.WaitForOutputAsync(ct));
            }
            await Task.WhenAll(workers.Select(w => w.StopAsync(ct)));
        }
    }

    [Fact]
    public async Task Issue89_LosingEnvelopeKeepsEventConflictAcrossReplay()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(Math.Abs).Wait(Pay, s => CorrelationId.Create($"batch-{s.Value}")).End(s => s.Value).Build();
        using var a = Worker(db, flow, Pay);
        using var b = Worker(db, flow, Pay);
        await a.StartAsync(ct);
        await b.StartAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var ingresses = new[] { a, b }.Select(w => w.Services.GetRequiredService<IWorkflowEventIngress>()).ToArray();
        await Task.WhenAll(Enumerable.Range(1, 8).Select(async n =>
        {
            var key = StartIdempotencyKey.Create($"batch-{n}");
            WorkflowInboundEvent Message(int input, string tag) => WorkflowInboundEvent.Create(
                Pay, EventId.Create($"{tag}-{n}"), CorrelationId.Create($"batch-{n}"), null, now,
                new WorkflowEventRoute.StartOrDeliver<int>(flow.DefinitionId, DefinitionVersion.Initial, key, input));
            var messages = new[] { Message(n, "pay"), Message(-n, "pay") };
            var results = await Task.WhenAll(ingresses.Select(async (ingress, i) => await ingress.AcceptAsync(messages[i], ct)));
            Assert.Single(results.OfType<WorkflowEventAcceptanceResult.Accepted>());
            var loser = Array.FindIndex(results, r => r is WorkflowEventAcceptanceResult.Rejected);
            Assert.InRange(loser, 0, 1);
            Assert.IsType<WorkflowEventAcceptanceRejection.EventConflict>(
                Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(results[loser]).Reason);
            Assert.IsType<WorkflowEventAcceptanceRejection.EventConflict>(
                Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(
                    await ingresses[loser].AcceptAsync(messages[loser], ct)).Reason);
            Assert.IsType<WorkflowEventAcceptanceRejection.StartConflict>(
                Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(
                    await ingresses[loser].AcceptAsync(Message(loser == 0 ? n : -n, "other"), ct)).Reason);
            Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(
                await ingresses[1 - loser].AcceptAsync(messages[1 - loser], ct));
            var original = a.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
            var started = await original.StartOrGetAsync(loser == 0 ? -n : n, key, ct);
            Assert.Equal(n, await started.WaitForOutputAsync(ct));
        }));
        await Task.WhenAll(a.StopAsync(ct), b.StopAsync(ct));
    }

    [Fact]
    public async Task Issue86_LongIdentifiersRemainDistinctThroughRecoveryAndReplay()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var bytes = new byte[3072];
        new Random(137).NextBytes(bytes);
        var prefix = Convert.ToBase64String(bytes);
        var flow = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(s => s).Wait(Pay, s => CorrelationId.Create(s.Value)).End(s => s.Value).Build();
        using var first = Worker(db, flow, Pay);
        await first.StartAsync(ct);
        var handle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var payments = new List<(string Input, StartIdempotencyKey Key, InstanceId Owner, EventId Event)>();
        foreach (var length in new[] { 2048, 4096 })
        foreach (var suffix in new[] { "A", "B" })
        {
            var input = prefix[..(length - 1)] + suffix;
            var key = StartIdempotencyKey.Create(length == 2048 ? "short-" + suffix : input);
            var invoice = (await handle.StartOrGetAsync(input, key, ct)).GetHandleOrThrow();
            var registration = await DurableObservation.ReadUntilAsync(invoice,
                snapshot => snapshot.ActiveWaits.Count > 0, ct);
            Assert.Equal(WorkflowInstanceStatus.Waiting, registration.Status);
            Assert.Equal(input, Assert.Single(registration.ActiveWaits).CorrelationId?.Value);
            payments.Add((input, key, invoice.InstanceId, EventId.Create(prefix + length + suffix)));
        }
        Assert.Equal(4, payments.Select(p => p.Owner).Distinct().Count());
        await first.StopAsync(ct);
        using var next = Worker(db, flow, Pay);
        await next.StartAsync(ct);
        handle = next.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var ingress = next.Services.GetRequiredService<IWorkflowEventIngress>();
        var inbox = next.Services.GetRequiredService<IWorkflowInboxStore>();
        foreach (var payment in payments)
        {
            var invoice = (await handle.StartOrGetAsync(payment.Input, payment.Key, ct)).GetHandleOrThrow();
            Assert.Equal(payment.Owner, invoice.InstanceId);
            var message = WorkflowInboundEvent.Create(Pay, payment.Event, CorrelationId.Create(payment.Input),
                null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Correlation(flow.DefinitionId));
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(message, ct));
            Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(message, ct));
            Assert.Equal(payment.Input, await invoice.WaitForOutputAsync(ct));
            Assert.Equal(payment.Input, await invoice.GetStateAsync<string>(ct));
            var stored = (await inbox.GetByEventIdAsync(payment.Event, ct)).Value;
            Assert.Equal(InboxRecordState.Applied, stored.State);
            Assert.Equal(payment.Owner, stored.InstanceId);
        }
        await next.StopAsync(ct);
    }

    private static IHost Worker<T>(PostgreSqlContainer db, DurableWorkflowDefinition<T, T> flow,
        params WorkflowEventContract[] signalReaders)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
        foreach (var signal in signalReaders) builder.Services.AddOrcaCoreEventReader(signal);
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
        return builder.Build();
    }

    private sealed class Lifecycle : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(DispatchResult.Success);
    }
}
