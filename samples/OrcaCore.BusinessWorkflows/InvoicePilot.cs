using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

internal sealed class SyntheticLookup : IOrderLookup
{
    public ValueTask LoadAsync(int id, int attempt, CancellationToken token)
    {
        if (id % 4 == 1 && attempt == 1) throw new TimeoutException("Synthetic order lookup timeout.");
        return ValueTask.CompletedTask;
    }
}

internal sealed class PostingReceipt : IWorkflowEventDispatcher
{
    private readonly ConcurrentDictionary<string, string> events = new();
    public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
    {
        if (!message.EventContract.Equals(InvoiceWorkflows.Posted) ||
            events.GetOrAdd(message.CorrelationId.Value, message.EventId.Value) != message.EventId.Value)
            throw new InvalidOperationException("Unexpected or duplicate invoice event.");
        return ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.Succeeded());
    }

    internal async Task<string> TakeAsync(int id, CancellationToken token)
    {
        string? eventId;
        while (!events.TryRemove($"invoice-{id}", out eventId)) await Task.Delay(30, token);
        return eventId;
    }
}

internal static class InvoicePilot
{
    private static void RegisterSteps(IServiceCollection services)
    {
        services.AddSingleton<IOrderLookup, SyntheticLookup>();
        services.AddTransient<LoadOrder>();
        services.AddTransient<CheckPrice>();
        services.AddTransient<CheckQuantity>();
        services.AddTransient<Extend>();
        services.AddTransient<DraftDebit>();
        services.AddTransient<DraftCredit>();
        services.AddTransient<OpenDispute>();
        services.AddTransient<AcceptMatch>();
        services.AddTransient<CheckTerm>();
        services.AddTransient<CheckEvidence>();
        services.AddTransient<Screen>();
        services.AddTransient<RegisterMatch>();
        services.AddTransient<AwaitConfirmation>();
        services.AddTransient<AwaitApproval>();
        services.AddTransient<ReadConfirmation>();
    }

    public static async Task RunAsync(string engine, int minimum, int minutes, bool load)
    {
        Program.Record(new { stage = load ? "load-start" : "start", engine, minimum, minutes, pid = Environment.ProcessId });
        if (engine == "Ephemeral") await PreviewAsync(minimum, minutes, load);
        else await ReconcileAsync(engine, minimum, minutes, load);
        Program.Record(new { stage = "passed", engine, pid = Environment.ProcessId });
    }

    private static async Task PreviewAsync(int minimum, int minutes, bool load)
    {
        var preview = InvoiceWorkflows.Preview();
        var parked = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<AwaitApproval>().End().Build();
        var timed = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Wait(InvoiceWorkflows.Confirmation, s => InvoiceBoundaries.ConfirmationKey(s.Value),
                TimeSpan.FromMilliseconds(150)).End().Build();
        var deadline = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).CompleteWithin(TimeSpan.FromMilliseconds(150))
            .Delay(TimeSpan.FromMinutes(1)).End().Build();
        var slow = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Then(async (_, token) => await Task.Delay(TimeSpan.FromMinutes(1), token))
            .WithStepTimeout(TimeSpan.FromMilliseconds(150)).End().Build();
        var services = new ServiceCollection();
        RegisterSteps(services);
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            TransientPools = [TransientPoolDefinition.Create(InvoiceWorkflows.Readers, 2)],
            TerminalRetention = EphemeralTerminalRetentionPolicy.Create(64, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10))
        }).AddWorkflow(preview).AddWorkflow(parked).AddWorkflow(timed).AddWorkflow(deadline).AddWorkflow(slow);
        await using var host = services.BuildServiceProvider();
        var registry = host.GetRequiredService<IWorkflowDefinitionRegistry>();
        var definition = registry.GetRequiredHandle(preview.Reference);
        await ExerciseAsync("Ephemeral", minimum, minutes, load, async (invoice, token) =>
        {
            var start = await definition.StartOrGetAsync(invoice, Key(invoice.Id), token);
            var handle = start.GetHandleOrThrow();
            var result = await handle.WaitForOutputAsync(token);
            await handle.WaitForSettlementAsync(token);
            return (result, null);
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var wait = (await registry.GetRequiredHandle(parked.Reference).StartOrGetAsync(1, StartIdempotencyKey.Create("cancel"), ct)).GetHandleOrThrow();
        await AwaitWaitAsync(wait, InvoiceBoundaries.CycleKey(1), ct);
        await wait.RequestCancellationAsync(ct);
        await wait.WaitForSettlementAsync(ct);
        var expiry = (await registry.GetRequiredHandle(timed.Reference).StartOrGetAsync(2, StartIdempotencyKey.Create("timeout"), ct)).GetHandleOrThrow();
        await expiry.WaitForSettlementAsync(ct);
        var cancelled = await wait.GetSnapshotAsync(ct);
        var expired = await expiry.GetSnapshotAsync(ct);
        async Task<WorkflowInstanceSnapshot> ObserveAsync(EphemeralWorkflowDefinition<int> flow, string key)
        {
            var start = await registry.GetRequiredHandle(flow.Reference).StartOrGetAsync(1, StartIdempotencyKey.Create(key), ct);
            var handle = start.GetHandleOrThrow();
            await handle.WaitForSettlementAsync(ct);
            return await handle.GetSnapshotAsync(ct);
        }
        var due = await ObserveAsync(deadline, "deadline");
        var attempt = await ObserveAsync(slow, "attempt");
        Program.Record(new { stage = "waits", cancelled = cancelled.Status.ToString(), wait = expired.Failure?.Code,
            deadline = due.Status.ToString(), attempt = attempt.Failure?.Code });
        if (cancelled.Status != WorkflowInstanceStatus.Cancelled || expired.Status != WorkflowInstanceStatus.Failed ||
            expired.Failure?.Code != "WF-WAIT-TIMEOUT" || due.Status != WorkflowInstanceStatus.TimedOut ||
            attempt.Status != WorkflowInstanceStatus.Failed || attempt.Failure?.Code != "WF-STEP-TIMEOUT" ||
            expired.ActiveWaits.Count + cancelled.ActiveWaits.Count + due.ActiveWaits.Count + attempt.ActiveWaits.Count != 0)
            throw new InvalidOperationException("Incorrect timeout or unsettled wait.");
    }

    private static async Task ReconcileAsync(string engine, int minimum, int minutes, bool load)
    {
        await using var database = new PostgreSqlBuilder("postgres:17.10").Build();
        await database.StartAsync();
        var options = new PostgreSqlDurableProviderOptions(database.GetConnectionString(), "public");
        var reconciliation = InvoiceWorkflows.Reconcile();
        var cycle = InvoiceBoundaries.AccountingCycle();
        var credit = InvoiceBoundaries.CreditCheck();
        var filing = InvoiceBoundaries.File();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var receipts = new PostingReceipt();
        builder.Logging.SetMinimumLevel(LogLevel.Warning).AddSimpleConsole();
        RegisterSteps(builder.Services);
        builder.Services.AddSingleton<IWorkflowEventDispatcher>(receipts);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(options);
        var catalog = builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("invoices"),
                Pools = [DurableResourcePoolDefinition.Create(InvoiceWorkflows.Ledger, 2, TimeSpan.FromMinutes(5))]
            }
        }).AddWorkflow(reconciliation);
        if (engine == "Dag")
        {
            catalog.AddWorkflow(credit).AddWorkflow(filing);
            builder.Services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 8 });
        }
        else catalog.AddWorkflow(cycle);

        using var host = builder.Build();
        var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var direct = registry.GetRequiredHandle(reconciliation.Reference);
        DagDefinitionHandle<Invoice>? dag = null;
        DagNodeRef<Match> last = null!;
        if (engine == "Dag")
            dag = InvoiceBoundaries.Register(host.Services.GetRequiredService<IDagDefinitionRegistry>(),
                reconciliation, credit, filing, out last);
        await host.StartAsync();
        try
        {
            await using var callbacks = new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(options)
                .AddOrcaCoreDurableEventIngress().BuildServiceProvider();
            async Task<WorkflowInstanceHandle> StartCycleAsync()
            {
                using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                return (await registry.GetRequiredHandle(cycle.Reference)
                    .StartOrGetAsync(1, StartIdempotencyKey.Create("cycle"), startup.Token)).GetHandleOrThrow();
            }
            // A serial load stage can outlast the five-minute approval wait.
            var accounting = dag is null && !load ? await StartCycleAsync() : null;
            var completed = await ExerciseAsync(engine, minimum, minutes, load, async (invoice, token) =>
            {
                Match result;
                if (dag is null)
                {
                    var handle = (await direct.StartOrGetAsync(invoice, Key(invoice.Id), token)).GetHandleOrThrow();
                    result = await handle.WaitForOutputAsync(token);
                }
                else
                {
                    var run = (await dag.StartOrGetAsync(invoice, Key(invoice.Id), token)).GetHandleOrThrow();
                    var terminal = await run.WaitForTerminalAsync(token);
                    if (terminal.Status != DagRunStatus.Succeeded || terminal.Nodes.Count != 3 ||
                        terminal.Nodes.Any(n => n.Status != DagNodeStatus.Succeeded) ||
                        await run.GetOutputAsync(last, token) is not DagNodeOutputResult<Match>.Available available)
                        throw new InvalidOperationException($"Failed invoice DAG {invoice.Id} ({terminal.Status}).");
                    result = available.Output;
                }
                return (result, await receipts.TakeAsync(invoice.Id, token));
            }, accounting is null ? null : (period, token) => VerifyCycleAsync(
                accounting, callbacks.GetRequiredService<IWorkflowEventIngress>(), period, token));
            if (load && dag is null)
            {
                accounting = await StartCycleAsync();
                var ingress = callbacks.GetRequiredService<IWorkflowEventIngress>();
                for (var period = 1; period <= completed; period++)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    await VerifyCycleAsync(accounting, ingress, period, timeout.Token);
                    Program.Record(new { stage = "signoffs", period, count = 2 });
                }
            }
            var pools = host.Services.GetRequiredService<IDurableResourcePoolManagement>();
            var ledger = await pools.GetAsync(InvoiceWorkflows.Ledger);
            if (ledger.ReservedUnits != 0 || ledger.QueuedRequestCount != 0)
                throw new InvalidOperationException("Leaked ledger reservation.");
            Program.Record(new { stage = "released", ledger.ReservedUnits, ledger.QueuedRequestCount });
            if (accounting is not null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await accounting.RequestCancellationAsync(timeout.Token);
                while ((await accounting.GetSnapshotAsync(timeout.Token)).Status != WorkflowInstanceStatus.Cancelled)
                    await Task.Delay(50, timeout.Token);
                Program.Record(new { stage = "rollover", period = completed + 1, cancelled = true });
            }
        }
        finally { await host.StopAsync(TimeSpan.FromSeconds(30)); }
    }

    private static StartIdempotencyKey Key(int n) => StartIdempotencyKey.Create($"invoice-{n}");

    private static async Task<int> ExerciseAsync(string engine, int minimum, int minutes, bool load,
        Func<Invoice, CancellationToken, Task<(Match Result, string? EventId)>> run,
        Func<int, CancellationToken, Task>? closePeriod = null)
    {
        async Task<object> RunOneAsync(int id, CancellationToken token)
        {
            var variant = (id - 1) % 4;
            var lines = Enumerable.Range(1, 12).Select(i => new InvoiceLine(i,
                i * 10 + (variant == 1 && i == 5 ? 1 : 0), i * 10, variant == 3 ? 10 : 2,
                variant == 3 ? 10 : variant == 2 && i == 7 ? 1 : 2)).ToArray();
            var input = new Invoice(id, lines, variant == 3 ? [1, 0] : [1, 2], variant != 3, variant);
            var (result, eventId) = await run(input, token);
            var expected = variant switch { 0 => "matched", 3 => "hold", _ => "dispute" };
            var total = variant switch { 1 => 1562, 3 => 7800, _ => 1560 };
            var missing = variant == 3 ? (engine == "Dag" ? 3 : 2) : 0;
            if (result.Invoice.Id != id || result.Total != total || result.Outcome != expected ||
                result.Route != (variant is 1 or 2 ? "dispute" : "reconcile") ||
                result.Attempt != (variant == 0 ? 2 : 1) || result.Missing != missing || !result.Reviewed ||
                result.Entries != 24 || result.Debits != total || result.Credits != total ||
                result.Checked != 12 || result.Cycles != variant || result.Protected != (engine != "Ephemeral") ||
                result.Variances != (variant is 1 or 2 ? 1 : 0))
                throw new InvalidOperationException($"Incorrect invoice result {id} ({result}).");
            return new { stage = "invoice", id, eventId, result.Total, result.Outcome, result.Cycles,
                result.Entries, result.Debits, result.Credits, result.Attempt, result.Route, result.Checked, result.Variances, result.Missing, result.Protected };
        }

        if (load) return await InvoiceLoad.MeasureAsync(minimum, RunOneAsync);

        var timer = Stopwatch.StartNew();
        var batch = 1;
        for (; batch <= minimum || timer.Elapsed.TotalMinutes < minutes; batch++)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await Task.WhenAll(Enumerable.Range((batch - 1) * 4 + 1, 4).Select(async id =>
                Program.Record(await RunOneAsync(id, timeout.Token))));
            if (closePeriod is not null) await closePeriod(batch, timeout.Token);
            Program.Record(new { stage = "batch", batch, elapsed = timer.Elapsed.TotalSeconds,
                signoffs = closePeriod is null ? 0 : 2, pid = Environment.ProcessId });
        }
        return batch - 1;
    }

    private static async Task AwaitWaitAsync(WorkflowInstanceHandle handle, CorrelationId key, CancellationToken token)
    {
        while (true)
        {
            var snapshot = await handle.GetSnapshotAsync(token);
            if (snapshot.ActiveWaits.Any(w => w.CorrelationId.Equals(key))) return;
            if (snapshot.Status is WorkflowInstanceStatus.Failed or WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.TimedOut)
                throw new InvalidOperationException($"Unexpected status {snapshot.Status} before {key}.");
            await Task.Delay(50, token);
        }
    }

    private static async Task VerifyCycleAsync(WorkflowInstanceHandle handle, IWorkflowEventIngress ingress,
        int period, CancellationToken token)
    {
        var route = new WorkflowEventRoute.Direct(handle.InstanceId);
        await AwaitWaitAsync(handle, InvoiceBoundaries.CycleKey(period), token);
        var approval = WorkflowInboundEvent.Create(InvoiceWorkflows.Approval, OrcaCore.EventId.Create($"approved-{period}"),
            InvoiceBoundaries.CycleKey(period), null, DateTimeOffset.UtcNow, route);
        if (await ingress.AcceptAsync(approval, token) is not WorkflowEventAcceptanceResult.Accepted)
            throw new InvalidOperationException("Approval was rejected.");
        await AwaitWaitAsync(handle, InvoiceBoundaries.ConfirmationKey(period), token);
        var confirmation = WorkflowInboundEvent<int>.Create(InvoiceWorkflows.Confirmation, OrcaCore.EventId.Create($"confirmed-{period}"),
            InvoiceBoundaries.ConfirmationKey(period), approval.EventId, DateTimeOffset.UtcNow, route, period);
        if (await ingress.AcceptAsync(confirmation, token) is not WorkflowEventAcceptanceResult.Accepted)
            throw new InvalidOperationException("Confirmation was rejected.");
        int[] responses = [2 * period, 2 * period + 1];
        foreach (var key in responses) await AwaitWaitAsync(handle, InvoiceBoundaries.SignoffKey(key), token);
        var parked = await handle.GetSnapshotAsync(token);
        if (parked.ActiveWaits.Count != 2)
            throw new InvalidOperationException("Signoff waits are not concurrent.");
        await Task.WhenAll(responses.Select(async key =>
        {
            var signoff = WorkflowInboundEvent<int>.Create(InvoiceWorkflows.Confirmation, OrcaCore.EventId.Create($"signed-{key}"),
                InvoiceBoundaries.SignoffKey(key), confirmation.EventId, DateTimeOffset.UtcNow, route, key);
            if (await ingress.AcceptAsync(signoff, token) is not WorkflowEventAcceptanceResult.Accepted ||
                await ingress.AcceptAsync(signoff, token) is not WorkflowEventAcceptanceResult.Duplicate)
                throw new InvalidOperationException("Signoff was lost or accepted twice.");
        }));
        await AwaitWaitAsync(handle, InvoiceBoundaries.CycleKey(period + 1), token);
    }
}
