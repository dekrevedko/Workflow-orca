using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;
using System.Collections.Concurrent;
using System.Text.Json;
using Npgsql;

await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
await db.StartAsync();
var trial = 0;
foreach (var spec in args)
{
    ++trial;
    var profile = spec.Split('/');
    var holdMs = int.Parse(profile[0]);
    var timeout = int.Parse(profile[1]);
    var zero = profile[2] == "zero";
    var peers = int.Parse(profile[3]);
    var count = int.Parse(profile[4]);
    var schema = "test" + trial;
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(70));
    var ct = limit.Token;
    await using var conn = new NpgsqlConnection(db.GetConnectionString());
    await conn.OpenAsync(ct);
    await using var create = new NpgsqlCommand($"create schema {schema}", conn);
    await create.ExecuteNonQueryAsync(ct);
    var block = new Slow();
    var lookup = new Lookup();
    var slow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(i => i).Delay(TimeSpan.FromMilliseconds(250)).Then<Slow>().End(s => s.Value).Build();
    var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
    if (zero) start.Delay(TimeSpan.FromMilliseconds(200));
    var retry = start.Then<Lookup>().WithRetry(2, TimeSpan.FromMilliseconds(zero ? 0 : 40))
        .WithStepTimeout(TimeSpan.FromSeconds(timeout)).End(s => s.Value).Build();
    IHost Worker()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<IMessageDispatcher, Lifecycle>().AddSingleton(block).AddSingleton(lookup);
        builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), schema));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("test"), Pools = [] }
        }).AddWorkflow(slow).AddWorkflow(retry);
        return builder.Build();
    }
    using var host = Worker();
    using var peer = peers == 2 ? Worker() : null;
    await host.StartAsync(ct);
    var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
    var paused = (await registry.GetRequiredHandle(slow.Reference).StartOrGetAsync(0, StartIdempotencyKey.Create("block"), ct)).GetHandleOrThrow();
    await block.Entered.Task.WaitAsync(ct);
    if (peer != null) await peer.StartAsync(ct);
    var handle = registry.GetRequiredHandle(retry.Reference);
    var begin = DateTimeOffset.UtcNow;
    var starts = Enumerable.Range(1, count).Select(n => Task.Run(async () =>
        (await handle.StartOrGetAsync(n, StartIdempotencyKey.Create("lookup-" + n), ct)).GetHandleOrThrow(), ct)).ToArray();
    DateTimeOffset released;
    try
    {
        if (!zero) await lookup.First.Task.WaitAsync(ct);
        await Task.Delay(holdMs, ct);
    }
    finally { released = DateTimeOffset.UtcNow; block.Resume.TrySetResult(); }
    var instances = await Task.WhenAll(starts);
    var outcomes = await Task.WhenAll(instances.Select(async instance =>
    {
        try { return (await instance.WaitForOutputAsync(ct)).ToString(); }
        catch (WorkflowOutputUnavailableException e) { return e.Failure?.Code ?? e.Status.ToString(); }
    }));
    if (await paused.WaitForOutputAsync(ct) != 0) throw new Exception("blocker");
    if (peer != null) await peer.StopAsync(ct);
    await host.StopAsync(ct);
    var store = host.Services.GetRequiredService<IWorkflowEventStore>();
    for (int i = 0; i < count; i++)
    {
        var instance = instances[i];
        var events = await store.LoadTailAsync(new WorkflowStreamId(instance.InstanceId), StreamVersion.Empty, ct);
        var timer = events.OfType<WorkflowTimerScheduledEvent>().Single();
        var fire = events.OfType<WorkflowTimerFiredEvent>().Single(e => e.TimerId == timer.TimerId || e.TimerId.Equals(timer.TimerId));
        var calls = lookup.Entries.Where(e => e.N == i + 1).ToArray();
        var second = calls.Length > 1 ? calls[1].At : (DateTimeOffset?)null;
        var identity = calls.Length > 0 && calls.Select(x => x.Op).Distinct().Count() == 1 && calls.Select(x => x.Attempt).SequenceEqual(Enumerable.Range(1, calls.Length));
        var done = events.OfType<WorkflowTerminalEvent>().Count();
        var json = new
        {
            trial,
            spec,
            item = i + 1,
            ok = outcomes[i] == (i + 1).ToString(),
            result = outcomes[i],
            attempts = calls.Length,
            identity,
            terminal = done,
            dueMs = (timer.FireAt - begin).TotalMilliseconds,
            fireMs = (fire.OccurredAt - timer.FireAt).TotalMilliseconds,
            firstMs = calls.Length == 0 ? (double?)null : (calls[0].At - timer.FireAt).TotalMilliseconds,
            secondMs = (second - timer.FireAt)?.TotalMilliseconds,
            secondBeforeRelease = second < released,
            blockEntries = block.Calls
        };
        Console.WriteLine("DATA " + JsonSerializer.Serialize(json));
    }
}

sealed class Lookup : IStep<int>
{
    public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentQueue<(int N, int Attempt, string Op, DateTimeOffset At)> Entries { get; } = new();
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> ctx, CancellationToken token)
    {
        Entries.Enqueue((ctx.State, ctx.Execution.AttemptNumber, ctx.Execution.OperationId.Value, DateTimeOffset.UtcNow));
        if (ctx.Execution.AttemptNumber == 1) { First.TrySetResult(); throw new TimeoutException("Synthetic lookup failure"); }
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
sealed class Slow : IStep<int>
{
    public int Calls;
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async ValueTask<StepResult> ExecuteAsync(StepContext<int> ctx, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        Entered.TrySetResult();
        await Resume.Task.WaitAsync(token);
        return new StepResult.Completed();
    }
}
sealed class Lifecycle : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) => Task.FromResult(DispatchResult.Success);
}
