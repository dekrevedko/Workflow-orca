using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

// Synthetic transport. The engine owns outbox retries. A unique PostgreSQL row owns the business effect.
internal sealed class ReviewBus(NpgsqlDataSource sink) : IWorkflowEventDispatcher
{
    private readonly ConcurrentDictionary<string, int> attempts = new();
    private readonly ConcurrentDictionary<string, WorkflowOutboundEvent> requests = new();
    private readonly ConcurrentDictionary<int, int> acknowledged = new();
    private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
    {
        try
        {
            var attempt = attempts.AddOrUpdate(message.EventId.Value, 1, (_, n) => n + 1);
            if (message.EventContract.Equals(Events.Requested))
            {
                var job = message.GetPayload(Events.Requested);
                if (!message.CorrelationId.Equals(CorrelationId.Create(job.Key)))
                    throw new InvalidOperationException("Request correlation drift.");
                // Lose the connection before accepting one job per batch.
                if (job.Document.Id % 4 == 1 && job.Role == "manager" && attempt == 1)
                    return Retry("CONNECTION_RESET");
                if (!requests.GetOrAdd(job.Key, message).EventId.Equals(message.EventId))
                    throw new InvalidOperationException("Two request IDs for one review.");
            }
            else if (message.EventContract.Equals(Events.Decided))
            {
                var decision = message.GetPayload(Events.Decided);
                if (!message.CorrelationId.Equals(CorrelationId.Create($"document-{decision.Id}")))
                    throw new InvalidOperationException("Decision correlation drift.");
                await using var command = sink.CreateCommand("""
                    insert into document_decisions (id, event_id, outcome) values (@id, @event, @outcome)
                    on conflict (id) do update set deliveries = document_decisions.deliveries + 1
                    where (document_decisions.event_id, document_decisions.outcome) =
                          (excluded.event_id, excluded.outcome)
                    returning deliveries
                    """);
                command.Parameters.AddWithValue("id", decision.Id);
                command.Parameters.AddWithValue("event", message.EventId.Value);
                command.Parameters.AddWithValue("outcome", decision.Outcome);
                if (await command.ExecuteScalarAsync(token) is not int deliveries)
                    throw new InvalidOperationException("Decision changed during redelivery.");
                // Commit succeeded but the transport lost the first acknowledgement.
                if (decision.Id % 4 == 1 && deliveries == 1) return Retry("ACK_LOST");
                acknowledged[decision.Id] = deliveries;
            }
            else throw new InvalidOperationException("Unexpected event contract.");
            return new WorkflowEventDispatchResult.Succeeded();
        }
        catch (Exception e)
        {
            failure.TrySetResult(e);
            return new WorkflowEventDispatchResult.PermanentFailure(WorkflowEventDispatchFailure.Create("BAD_EFFECT"));
        }
    }

    internal void FinishBatch(Document[] docs)
    {
        if (failure.Task.IsCompleted || requests.Count != docs.Length * 3 ||
            attempts.Count != docs.Length * 4 || acknowledged.Count != docs.Length)
            throw new InvalidOperationException("Unexpected dispatch count or failure.");
        requests.Clear();
        attempts.Clear();
        acknowledged.Clear();
    }

    private static WorkflowEventDispatchResult Retry(string code) =>
        new WorkflowEventDispatchResult.RetryableFailure(WorkflowEventDispatchFailure.Create(code));

    public async Task WaitAsync(Func<bool> ready, CancellationToken token)
    {
        while (!ready())
        {
            if (failure.Task.IsCompleted) throw await failure.Task;
            await Task.Delay(30, token);
        }
        if (failure.Task.IsCompleted) throw await failure.Task;
    }

    public Task WaitForDecisionsAsync(Document[] documents, CancellationToken token) =>
        WaitAsync(() => documents.All(x => acknowledged.ContainsKey(x.Id)), token);

    public async Task ReviewAsync(Document document, Workers workers, IWorkflowEventIngress ingress, CancellationToken token)
    {
        var jobs = new[] { new Job(document, "manager"), new Job(document, "compliance"), new Job(document, "signature") };
        await WaitAsync(() => jobs.All(j => requests.ContainsKey(j.Key)), token);
        var messages = jobs.Select(j => requests[j.Key]).ToArray();
        var results = await Task.WhenAll(messages.Select(async message =>
        {
            var job = message.GetPayload(Events.Requested);
            if (job.Document != document) throw new InvalidOperationException("Payload drift.");
            var verdict = await workers.RunAsync(job, token);
            return WorkflowInboundEvent<Verdict>.Create(Events.Completed, EventId.Create($"response-{job.Key}"),
                message.CorrelationId, message.EventId, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(message.OriginInstanceId), verdict);
        }));
        // Submit all three responses concurrently, in reverse request order.
        await Task.WhenAll(results.Reverse().Select(async (response, index) =>
        {
            // Deterministic jitter rotates the last responder across documents.
            await Task.Delay((document.Id + index) % 3 * 25, token);
            if (await ingress.AcceptAsync(response, token) is not WorkflowEventAcceptanceResult.Accepted ||
                await ingress.AcceptAsync(response, token) is not WorkflowEventAcceptanceResult.Duplicate)
                throw new InvalidOperationException("Response was lost or duplicate was accepted twice.");
        }));
        for (var i = 0; i < jobs.Length; i++)
        {
            int count = attempts[messages[i].EventId.Value];
            if (document.Id % 4 == 1 && i == 0 && count < 2) throw new InvalidOperationException("Missing request retry.");
            Program.Record(new { stage = "review", id = document.Id, role = jobs[i].Role,
                delay = jobs[i].DelayMs, jitter = (document.Id + 2 - i) % 3 * 25,
                request = messages[i].EventId.Value, attempts = count,
                response = results[i].EventId.Value, duplicate = true, child = messages[i].OriginInstanceId.Value });
        }
    }
}

internal sealed class Workers : IAsyncDisposable
{
    private readonly ServiceProvider services;
    private readonly Dictionary<int, EphemeralDefinitionHandle<Job, Verdict>> definitions;

    public Workers()
    {
        var collection = new ServiceCollection();
        var catalog = collection.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            TerminalRetention = EphemeralTerminalRetentionPolicy.Create(64, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10)),
            TransientPools = []
        });
        var workflows = new[] { 40, 120, 240 }.ToDictionary(delay => delay, delay =>
            Workflow.Ephemeral<Job>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<Job>(j => j).Delay(TimeSpan.FromMilliseconds(delay)).End(s => s.Value.Check()).Build());
        foreach (var workflow in workflows.Values) catalog.AddWorkflow(workflow);
        services = collection.BuildServiceProvider();
        var registry = services.GetRequiredService<IWorkflowDefinitionRegistry>();
        definitions = workflows.ToDictionary(p => p.Key, p => registry.GetRequiredHandle(p.Value.Reference));
    }

    internal async Task<Verdict> RunAsync(Job job, CancellationToken token)
    {
        var result = await definitions[job.DelayMs].StartOrGetAsync(job, StartIdempotencyKey.Create(job.Key), token);
        var handle = result.GetHandleOrThrow();
        var verdict = await handle.WaitForOutputAsync(token);
        await handle.WaitForSettlementAsync(token);
        return verdict;
    }

    public ValueTask DisposeAsync() => services.DisposeAsync();
}
