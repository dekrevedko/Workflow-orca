using System.Text.Json;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrcaCore;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

internal static class Program
{
    internal static void Record(object value) => Console.WriteLine("BUSINESS " + JsonSerializer.Serialize(value));

    private static async Task Main(string[] args)
    {
        var scenario = args.ElementAtOrDefault(0) ?? "Ephemeral";
        var load = args.Length == 4 && args[3] == "load";
        if ((!load && args.Length > 3) || scenario is not ("Document" or "Ephemeral" or "Durable" or "Dag") ||
            !int.TryParse(args.ElementAtOrDefault(1) ?? "1", out var batches) || batches is < 1 or > 1000 ||
            !int.TryParse(args.ElementAtOrDefault(2) ?? "0", out var minutes) || minutes is < 0 or > 720 ||
            (load && (scenario == "Document" || minutes != 0 || batches < 8)))
            throw new ArgumentException("Expected Ephemeral|Durable|Dag|Document [batches 1-1000] [minutes 0-720]. Optional load requires an invoice engine, 8+ batches and 0 minutes.");
        if (scenario != "Document")
        {
            await InvoicePilot.RunAsync(scenario, batches, minutes, load);
            return;
        }
        await using var database = new PostgreSqlBuilder("postgres:17.10").Build();
        await database.StartAsync();
        var options = new PostgreSqlDurableProviderOptions(database.GetConnectionString(), "public");
        await using var sink = NpgsqlDataSource.Create(database.GetConnectionString());
        await using (var create = sink.CreateCommand("""
            create table document_decisions (
                id int primary key, event_id text unique not null, outcome text not null,
                deliveries int not null default 1)
            """))
            await create.ExecuteNonQueryAsync();

        var bus = new ReviewBus(sink);
        await using var workers = new Workers();
        var flows = new DocumentWorkflows();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Logging.SetMinimumLevel(LogLevel.Warning).AddSimpleConsole();
        builder.Services.AddSingleton<IWorkflowEventDispatcher>(bus);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>();
        builder.Services.AddTransient<ReadReview>();
        builder.Services.AddTransient<ReadSummary>();
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(options);
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("documents"), Pools = [] }
        }).AddWorkflow(flows.Review).AddWorkflow(flows.FinalizeDocument).AddWorkflow(flows.Subscriber);
        builder.Services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 16 });
        using var host = builder.Build();
        var dag = flows.Register(host.Services.GetRequiredService<IDagDefinitionRegistry>(), out var end);
        var listeners = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flows.Subscriber.Reference);
        var completedBatches = 0;
        var measured = TimeSpan.Zero;
        await host.StartAsync();
        try
        {
            await using var callbacks = new ServiceCollection().AddOrcaCorePostgreSqlDurableProvider(options)
                .AddOrcaCoreDurableEventIngress().BuildServiceProvider();
            var ingress = callbacks.GetRequiredService<IWorkflowEventIngress>();
            Record(new { stage = "start", batches, minutes, pid = Environment.ProcessId });
            for (var batch = 1; batch <= batches || measured.TotalMinutes < minutes; batch++)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var token = deadline.Token;
                var timer = Stopwatch.StartNew();
                var first = 4 * (batch - 1) + 1;
                Document[] docs = [new(first, 5000, false, true), new(first + 1, 5001, false, true),
                    new(first + 2, 120, true, true), new(first + 3, 100, false, false)];
                string[] expected = ["approved", "declined", "blocked", "needs-signature"];
                var subscriptions = await Task.WhenAll(new[] { "audit", "notifications" }.Select(async name =>
                {
                    var input = new Subscription(batch, name);
                    var started = await listeners.StartOrGetAsync(input, StartIdempotencyKey.Create($"{name}-{batch}"), token);
                    var handle = started.GetHandleOrThrow();
                    while ((await handle.GetSnapshotAsync(token)).ActiveWaits.Count != 1)
                        await Task.Delay(30, token);
                    return (input, handle);
                }));

                await Task.WhenAll(docs.Select(async (doc, i) =>
                {
                    var start = await dag.StartOrGetAsync(doc, StartIdempotencyKey.Create($"doc-{doc.Id}"), token);
                    var run = start.GetHandleOrThrow();
                    var replay = await dag.StartOrGetAsync(doc, StartIdempotencyKey.Create($"doc-{doc.Id}"), token);
                    if (!run.RunId.Equals(replay.GetHandleOrThrow().RunId))
                        throw new InvalidOperationException("Duplicate submission created a second DAG.");
                    var terminal = run.WaitForTerminalAsync(token);
                    await bus.ReviewAsync(doc, workers, ingress, token);
                    var state = await terminal;
                    if (state.Status != DagRunStatus.Succeeded || state.Nodes.Count != 4 ||
                        state.Nodes.Any(n => n.Status != DagNodeStatus.Succeeded) ||
                        await run.GetOutputAsync(end, token) is not DagNodeOutputResult<Decision>.Available result ||
                        result.Output != new Decision(doc.Id, expected[i]))
                        throw new InvalidOperationException($"Document {doc.Id} did not reach the expected decision.");
                    Record(new { stage = "joined", id = doc.Id, run = run.RunId.ToString(), nodes = state.Nodes.Count,
                        replay = true, outcome = result.Output.Outcome });
                }));
                await bus.WaitForDecisionsAsync(docs, token);
                var stored = new List<string>();
                await using (var read = sink.CreateCommand(
                    "select id, event_id, outcome, deliveries from document_decisions where id >= @first order by id"))
                {
                    read.Parameters.AddWithValue("first", first);
                    await using var rows = await read.ExecuteReaderAsync(token);
                    foreach (var (doc, outcome) in docs.Zip(expected))
                    {
                        if (!await rows.ReadAsync(token) || rows.GetInt32(0) != doc.Id || rows.GetString(2) != outcome ||
                            rows.GetInt32(3) != (doc.Id == first ? 2 : 1))
                            throw new InvalidOperationException("Incorrect effect count or outcome.");
                        stored.Add($"{rows.GetInt32(0)}={rows.GetString(2)}");
                        Record(new { stage = "decision", id = rows.GetInt32(0), outcome = rows.GetString(2),
                            eventId = rows.GetString(1), deliveries = rows.GetInt32(3) });
                    }
                    if (await rows.ReadAsync(token)) throw new InvalidOperationException("Unexpected decision.");
                }

                var summary = string.Join(",", stored);
                async Task ActivateAsync(Subscription input)
                {
                    var activate = WorkflowInboundEvent.Create(Events.Activate,
                        OrcaCore.EventId.Create($"activate-{input.Subscriber}-{batch}"), Events.Subscriber(input), null,
                        DateTimeOffset.UtcNow, new WorkflowEventRoute.Correlation(flows.SubscriberId));
                    if (await ingress.AcceptAsync(activate, token) is not WorkflowEventAcceptanceResult.Accepted)
                        throw new InvalidOperationException("Could not activate subscription.");
                }

                // Both subscriptions exist before fan-out. Only audit is live at the batch correlation.
                await ActivateAsync(subscriptions[0].input);
                while (!(await subscriptions[0].handle.GetSnapshotAsync(token)).ActiveWaits
                       .Any(w => w.CorrelationId.Equals(Events.Batch(batch))))
                    await Task.Delay(30, token);
                var close = WorkflowInboundEvent<string>.Create(Events.Summary, OrcaCore.EventId.Create($"close-{batch}"),
                    Events.Batch(batch), null, DateTimeOffset.UtcNow, new WorkflowEventRoute.DefinitionFanout(flows.SubscriberId), summary);
                if (await ingress.AcceptAsync(close, token) is not WorkflowEventAcceptanceResult.Accepted ||
                    await ingress.AcceptAsync(close, token) is not WorkflowEventAcceptanceResult.Duplicate)
                    throw new InvalidOperationException("Fan-out delivery was lost or repeated.");
                var inbox = callbacks.GetRequiredService<IWorkflowInboxStore>();
                var targets = await inbox.ListDefinitionFanoutTargetsAsync(close.EventId, token);
                if (targets.Count != subscriptions.Length ||
                    subscriptions.Any(item => !targets.Any(t => item.handle.InstanceId.Equals(t.InstanceId))))
                    throw new InvalidOperationException("Incorrect set of subscribers.");

                foreach (var item in subscriptions)
                {
                    // Notification is released only after audit, consuming the already committed fan-out.
                    if (item.input.Subscriber == "notifications") await ActivateAsync(item.input);
                    var result = await item.handle.WaitForOutputAsync(token);
                    if (result != item.input with { Summary = summary })
                        throw new InvalidOperationException("Subscriber observed a different batch.");
                    Record(new { stage = "subscriber", batch, subscriber = result.Subscriber,
                        instance = item.handle.InstanceId.Value, summary = result.Summary, eventId = close.EventId.Value });
                }
                var completed = await inbox.ListDefinitionFanoutTargetsAsync(close.EventId, token);
                if (completed.Count != 2 || completed.Any(t => t.State != InboxRecordState.Applied))
                    throw new InvalidOperationException("Unconsumed fan-out records.");
                bus.FinishBatch(docs);
                var elapsed = timer.Elapsed;
                measured += elapsed;
                completedBatches++;
                Record(new { stage = "batch", batch, pid = Environment.ProcessId, targets = completed.Count,
                    elapsed = elapsed.TotalSeconds, duplicateFanout = true });
            }
        }
        finally { await host.StopAsync(TimeSpan.FromSeconds(30)); }
        Record(new { stage = "passed", batches = completedBatches, seconds = measured.TotalSeconds, pid = Environment.ProcessId });
    }
}
