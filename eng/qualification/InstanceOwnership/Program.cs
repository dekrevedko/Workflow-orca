using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Testcontainers.PostgreSql;

internal static partial class Program
{
    static readonly ResourcePoolName Pool = ResourcePoolName.Create("single-slot");
    static readonly WorkflowEventContract Signal = WorkflowEventContract.Create(EventName.Create("release"), EventContractVersion.Initial);
    static readonly ConcurrentDictionary<int, Gate> Gates = new();
    static readonly ConcurrentQueue<int> Arrival = new();
    static readonly ConcurrentQueue<DateTimeOffset> Starts = new();
    static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);
    static readonly CancellationTokenSource Limit = new(TimeSpan.FromMinutes(6));
    static CancellationToken Ct => Limit.Token;
    static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    static void Record(string stage, object data) => Console.WriteLine("OWNER " + JsonSerializer.Serialize(new { stage, data }));
    static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    static StartIdempotencyKey Key(string key) => StartIdempotencyKey.Create(key);
    static Gate Get(int id) => Gates.GetOrAdd(id, static _ => new Gate());
    static async Task Until(Func<Task<bool>> condition)
    {
        while (!await condition()) await Task.Delay(20, Ct);
    }

    static IHost HostFor(string connection, string schema, string host = "A")
    {
        var services = Host.CreateEmptyApplicationBuilder(null);
        services.Services.AddSingleton<IMessageDispatcher, Discard>().AddSingleton(new Block(host)).AddSingleton<Serve>().AddSingleton<Sensor>();
        services.Services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
        services.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions
            {
                PartitionId = ResourceGovernancePartitionId.Create("owner-pilot"),
                Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromMinutes(5))]
            }
        }).AddWorkflow(Idle).AddWorkflow(Work).AddWorkflow(Fast).AddWorkflow(Queue).AddWorkflow(Monitor);
        return services.Build();
    }

    static IWorkflowDefinitionRegistry Catalog(IHost host) => host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
    static CorrelationId Correlation(int id) => CorrelationId.Create($"wake-{id}");
    static async Task Wake(IHost host, WorkflowInstanceHandle<int> target, int value)
    {
        var message = WorkflowInboundEvent.Create(Signal, EventId.Create($"event-{value}"), Correlation(value),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(target.InstanceId));
        Check(await host.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, Ct)
            is WorkflowEventAcceptanceResult.Accepted, "Event not accepted");
        Check(await target.WaitForOutputAsync(Ct) == value, "Wrong resumed output");
    }

    static async Task Main(string[] args)
    {
        await using var db = new PostgreSqlBuilder("postgres:17.10").Build();
        await db.StartAsync(Ct);
        Record("start", new { mode = args[0], source = args[1] });
        if (args[0] == "Restore") await Restore(db);
        else await Load(db.GetConnectionString(), args[1] == "baseline");
        Record("passed", new { });
    }

    static async Task Load(string connection, bool baseline)
    {
        using var a = HostFor(connection, "public");
        using var b = HostFor(connection, "public", "B");
        await a.StartAsync(Ct);
        await b.StartAsync(Ct);
        var idle = Catalog(a).GetRequiredHandle(Idle.Reference);
        var watch = Stopwatch.GetTimestamp();
        var keys = new List<InstanceId>();
        for (var i = 0; i < 48; i++)
        {
            var h = (await idle.StartOrGetAsync(i, Key($"idle-{i}"), Ct)).GetHandleOrThrow();
            await Until(async () => (await h.GetSnapshotAsync(Ct)).ActiveWaits.Count == 1);
            keys.Add(h.InstanceId);
        }
        Record("idle", new { count = keys.Count, seconds = Elapsed(watch) / 1000 });
        var work = Catalog(a).GetRequiredHandle(Work.Reference);
        var peer = Catalog(b).GetRequiredHandle(Work.Reference);
        var startTasks = Enumerable.Range(1, 4).Select(i => Task.Run(async () =>
            (await work.StartOrGetAsync(i, Key($"hot-{i}"), Ct)).GetHandleOrThrow(), Ct)).ToArray();
        var held = await Task.WhenAll(Enumerable.Range(1, 4).Select(i => Get(i).Entry.Task.WaitAsync(Ct)));
        var fast = Catalog(b).GetRequiredHandle(Fast.Reference);
        var hot = Enumerable.Range(0, 24).Select(async _ =>
        {
            var time = Stopwatch.GetTimestamp();
            var same = (await peer.StartOrGetAsync(1, Key("hot-1"), Ct)).GetHandleOrThrow();
            Check(same.InstanceId.Equals(held[0]), "Split binding");
            return Elapsed(time);
        }).ToArray();
        watch = Stopwatch.GetTimestamp();
        var unrelated = new List<double>();
        for (var i = 0; i < 36; i++)
        {
            var time = Stopwatch.GetTimestamp();
            var done = (await fast.StartOrGetAsync(i, Key($"fast-{i}"), Ct)).GetHandleOrThrow();
            Check(await done.WaitForOutputAsync(Ct) == i, "Wrong unrelated output");
            unrelated.Add(Elapsed(time));
        }
        Record("unrelated", new { latencyMs = Stats(unrelated), seconds = Elapsed(watch) / 1000, hotReturned = hot.Count(t => t.IsCompletedSuccessfully) });

        // A quiet 22 s interval includes two grant renewals and repeated activity observations.
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(Ct);
        async Task<long> Count(string query)
        {
            await using var cmd = new NpgsqlCommand(query, observer);
            cmd.Parameters.AddWithValue("ids", held.Select(h => h.Value).ToArray());
            cmd.Parameters.AddWithValue("idle", keys.Select(k => k.Value).ToArray());
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(Ct));
        }
        const string Updates = "select coalesce(sum(n_tup_upd),0)::bigint from pg_stat_user_tables";
        async Task<Dictionary<Guid, (Guid Boot, long Epoch, long Revision)>> ReadGrants()
        {
            await using var cmd = new NpgsqlCommand("""
                select instance_id, (payload::jsonb->'Current'->>'Boot')::uuid,
                       (payload::jsonb->'Current'->>'Epoch')::bigint,
                       (payload::jsonb->'Current'->>'Revision')::bigint
                from orcacore_instance_authority where instance_id = any(@ids)
                """, observer);
            cmd.Parameters.AddWithValue("ids", held.Select(h => h.Value).ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(Ct);
            var rows = new Dictionary<Guid, (Guid, long, long)>();
            while (await reader.ReadAsync(Ct)) rows.Add(reader.GetGuid(0), (reader.GetGuid(1), reader.GetInt64(2), reader.GetInt64(3)));
            Check(rows.Count == held.Length, "Missing held instance");
            return rows;
        }
        const string IdleGrants = "select count(*) from orcacore_instance_authority where instance_id = any(@idle) and payload::jsonb->>'Current' is not null";
        const string Writes = "select coalesce(sum(n_tup_upd),0)::bigint from pg_stat_user_tables where relname='orcacore_instance_authority'";
        await Task.Delay(2000, Ct);
        watch = Stopwatch.GetTimestamp();
        var updates = await Count(Updates);
        var authWrites = await Count(Writes);
        var before = baseline ? null : await ReadGrants();
        await Task.Delay(22000, Ct);
        long[]? renewals = null;
        if (before is not null)
        {
            var after = await ReadGrants();
            renewals = before.Select(pair =>
            {
                var current = after[pair.Key];
                Check(current.Boot == pair.Value.Boot && current.Epoch == pair.Value.Epoch, "Hot owner changed");
                return current.Revision - pair.Value.Revision;
            }).ToArray();
            Check(await Count("select count(*) from orcacore_instance_authority where instance_id = any(@idle)") == keys.Count,
                "Missing idle authority");
        }
        long? idleGrants = baseline ? null : await Count(IdleGrants);
        Record("pressure", new { seconds = Elapsed(watch) / 1000, held = held.Length,
            totalUpdates = await Count(Updates) - updates, authorityUpdates = await Count(Writes) - authWrites,
            grantRenewals = renewals?.Sum(), renewals, idleGrants });
        if (!baseline) Check(renewals!.All(n => n >= 2) && idleGrants == 0, "Missing live renewals or held idle grants");

        var cancellations = new List<double>();
        for (var i = 0; i < held.Length; i++)
        {
            var gate = Get(i + 1);
            Check(gate.Host is "A" or "B" && !gate.Cancelled.Task.IsCompleted, "Unexpected prior cancellation");
            var remote = gate.Host == "A" ? peer : work;
            var h = await remote.GetInstanceAsync(held[i], Ct);
            var time = Stopwatch.GetTimestamp();
            var request = h.RequestCancellationAsync(Ct).AsTask();
            var sent = await Get(i + 1).Cancelled.Task.WaitAsync(Ct);
            Check(sent >= time, "Early cancellation");
            cancellations.Add(Stopwatch.GetElapsedTime(time, sent).TotalMilliseconds);
            Get(i + 1).Release.TrySetResult();
            Check(await request == WorkflowCancellationRequestStatus.Requested, "Wrong cancellation status");
            await Until(async () => (await h.GetSnapshotAsync(Ct)).Status == WorkflowInstanceStatus.Cancelled);
        }
        await Task.WhenAll(startTasks);
        var repeat = await Task.WhenAll(hot);
        var entries = Enumerable.Range(1, 4).Select(i => Get(i).Entries).ToArray();
        Record("hot", new { duplicateLatencyMs = Stats(repeat), entries, cancellationTokenMs = Stats(cancellations) });
        if (!baseline) Check(entries.All(n => n == 1), "Duplicate physical entry");

        var queue = Catalog(a).GetRequiredHandle(Queue.Reference);
        var pools = a.Services.GetRequiredService<IDurableResourcePoolManagement>();
        var head = Task.Run(async () => (await queue.StartOrGetAsync(0, Key("head"), Ct)).GetHandleOrThrow(), Ct);
        await Get(0).Entry.Task.WaitAsync(Ct);
        var waiting = new List<WorkflowInstanceHandle<int>>();
        for (var n = 1; n <= 8; n++)
        {
            waiting.Add((await queue.StartOrGetAsync(n, Key($"tail-{n}"), Ct)).GetHandleOrThrow());
            await Until(async () => (await pools.GetAsync(Pool, Ct)).QueuedRequestCount == n);
        }
        watch = Stopwatch.GetTimestamp();
        Get(0).Release.SetResult();
        Check(await (await head).WaitForOutputAsync(Ct) == 0, "Wrong head");
        var outcomes = await Task.WhenAll(waiting.Select(async h => await h.WaitForOutputAsync(Ct)));
        var end = await pools.GetAsync(Pool, Ct);
        Record("queue", new { order = Arrival.ToArray(), elapsedMs = Elapsed(watch), end.QueuedRequestCount, end.ReservedUnits });
        Check(outcomes.SequenceEqual(Enumerable.Range(1, 8)) && Arrival.SequenceEqual(Enumerable.Range(0, 9))
            && end.QueuedRequestCount == 0 && end.ReservedUnits == 0, "Invalid queue order or leaked capacity");

        var target = Catalog(a).GetRequiredHandle(Monitor.Reference);
        var monitored = (await target.StartOrGetAsync(1, Key("deadline"), Ct)).GetHandleOrThrow();
        await Until(async () => (await monitored.GetSnapshotAsync(Ct)).Status == WorkflowInstanceStatus.TimedOut);
        var snapshot = await monitored.GetSnapshotAsync(Ct);
        var due = snapshot.StartedAt + Budget;
        var late = Starts.Count(t => t >= due);
        Record("deadline", new { entries = Starts.Count, late, lastDeltaMs = (Starts.Last() - due).TotalMilliseconds,
            observedDeltaMs = (DateTimeOffset.UtcNow - due).TotalMilliseconds });
        if (!baseline) Check(late <= 1, "Repeated step admission after deadline");
        watch = Stopwatch.GetTimestamp();
        await a.StopAsync(Ct);
        await b.StopAsync(Ct);
        Record("drain", new { elapsedMs = Elapsed(watch) });
        using var fresh = HostFor(connection, "public");
        watch = Stopwatch.GetTimestamp();
        await fresh.StartAsync(Ct);
        var recovered = Catalog(fresh).GetRequiredHandle(Idle.Reference);
        await Wake(fresh, await recovered.GetInstanceAsync(keys[0], Ct), 0);
        Record("cold", new { elapsedMs = Elapsed(watch) });
        await fresh.StopAsync(Ct);
    }

    static object Stats(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return new { n = sorted.Length, min = sorted[0], median = sorted[(sorted.Length - 1) / 2],
            p95 = sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1], max = sorted[^1] };
    }

    static readonly DurableWorkflowDefinition<int, int> Idle = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(n => n).Wait(Signal, s => Correlation(s.Value)).End(s => s.Value).Build();
    static readonly DurableWorkflowDefinition<int, int> Fast = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(n => n).End(s => s.Value).Build();
    static readonly DurableWorkflowDefinition<int, int> Work = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(n => n).Then<Block>().End(s => s.Value).Build();
    static readonly DurableWorkflowDefinition<int, int> Queue = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(n => n).AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), b => b.Then<Serve>())
        .End(s => s.Value).Build();
    static readonly DurableWorkflowDefinition<int, int> Monitor = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
        .Init<int>(n => n).CompleteWithin(Budget).While(_ => true, b => b.Then<Sensor>()).End(s => s.Value).Build();

    sealed class Discard : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite message, CancellationToken token) => Task.FromResult(DispatchResult.Success);
    }
    sealed class Gate
    {
        public TaskCompletionSource<InstanceId> Entry { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<long> Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Host;
        public int Entries;
    }
    sealed class Block(string host) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken ct)
        {
            var gate = Get(context.State);
            if (Interlocked.Increment(ref gate.Entries) == 1) gate.Host = host;
            gate.Entry.TrySetResult(context.Execution.WorkflowInstanceId);
            using var registration = ct.Register(() => gate.Cancelled.TrySetResult(Stopwatch.GetTimestamp()));
            await gate.Release.Task.WaitAsync(Ct);
            ct.ThrowIfCancellationRequested();
            return new StepResult.Completed();
        }
    }
    sealed class Serve : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken ct)
        {
            Arrival.Enqueue(context.State);
            if (context.State == 0)
            {
                Get(0).Entry.TrySetResult(context.Execution.WorkflowInstanceId);
                await Get(0).Release.Task.WaitAsync(ct);
            }
            return new StepResult.Completed();
        }
    }
    sealed class Sensor : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken ct)
        {
            Starts.Enqueue(DateTimeOffset.UtcNow);
            await Task.Delay(30, ct);
            return new StepResult.Completed();
        }
    }
}
