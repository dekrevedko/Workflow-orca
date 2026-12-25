using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.ProviderCertification;

// Each run has its own Docker schema. Business transactions always go straight
// to the container, even when a worker loses all routes to its workflow store.
public sealed class DistributedResourceCertification(string schema, Func<int, IServiceCollection> services,
    Func<DbConnection> business, Type provider, int storePort, bool postgres)
{
    private readonly ExecutionResourceName resource = ExecutionResourceName.Create("bank");
    private readonly string accounts = schema + "_accounts";
    private readonly string receipts = schema + "_receipts";
    private readonly ConcurrentQueue<(int Job, int Attempt, int Worker, string Operation)> entries = [];
    private readonly ConcurrentQueue<string> metrics = [];
    private readonly ConcurrentQueue<(int Job, int Attempt, string Outcome)> transactions = [];
    private int active, peak, rollbacks, duplicates;

    private MeterListener Listen()
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == OrcaCoreDiagnostics.DurableSourceName &&
                instrument.Name == "orca.execution_resource.policy_decisions")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => metrics.Enqueue((string)tags[0].Value!));
        listener.Start();
        return listener;
    }

    private DurableEngineHostOptions Options(int slots) => new()
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
        ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("bank"), Pools = [] },
        // Leave all charges in the rolling window for exact reconciliation.
        ExecutionResources = ExecutionResourceCatalog.Create(c =>
            c.For(resource).Distributed().MaxConcurrent(slots).MaxStarts(1000, TimeSpan.FromHours(1)))
    };

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Barrier
    {
        internal readonly TaskCompletionSource<InstanceId> Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = Signal(), Submit = Signal(), Submitted = Signal(), Return = Signal();
    }

    private sealed class Post(DistributedResourceCertification test, int worker, CancellationToken budget,
        Barrier? barrier = null, int? loseReplyForJob = null, TaskCompletionSource? firstFour = null) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Assert.Null(context.ResourceLease);
            var execution = context.Execution;
            var job = context.State;
            test.entries.Enqueue((job, execution.AttemptNumber, worker, execution.OperationId.Value.ToString()));
            var count = Interlocked.Increment(ref test.active);
            int old;
            while ((old = test.peak) < count && Interlocked.CompareExchange(ref test.peak, count, old) != old) { }
            try
            {
                if (firstFour is not null && !firstFour.Task.IsCompleted)
                {
                    // Make the first four admitted bodies overlap even on slow stores.
                    // Never hold a business connection or a row lock at this barrier.
                    if (count == 4) firstFour.TrySetResult();
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(token, budget);
                    await firstFour.Task.WaitAsync(wait.Token);
                }
                if (barrier is not null && job == 0)
                {
                    // Deliberately uncooperative downstream operation. Cancellation
                    // cannot retract an effect that has already left the worker.
                    using var registration = token.Register(() => barrier.Cancelled.TrySetResult());
                    Assert.True(barrier.Entered.TrySetResult(execution.WorkflowInstanceId));
                    await barrier.Submit.Task.WaitAsync(budget);
                    await test.WriteAsync(job, execution.AttemptNumber, false, false, budget);
                    barrier.Submitted.SetResult();
                    await barrier.Return.Task.WaitAsync(budget);
                }
                else
                {
                    var rollback = barrier is null && job % 9 == 0 && execution.AttemptNumber == 1;
                    await test.WriteAsync(job, execution.AttemptNumber, rollback, barrier is null, token);
                    if (job == loseReplyForJob && execution.AttemptNumber == 1)
                        throw new IOException("Injected loss of the business commit acknowledgement.");
                }
                context.ReplaceState(barrier is null ? 1 : worker + 1);
                return new StepResult.Completed();
            }
            catch (Exception error)
            {
                // Host workers need not inherit the runner's test output context.
                // Collect the error here and report it from the observing test.
                test.transactions.Enqueue((job, execution.AttemptNumber, error.GetType().Name));
                if (error is not IOException)
                    TestContext.Current.TestOutputHelper?.WriteLine($"job={job} attempt={execution.AttemptNumber} error={error}");
                throw;
            }
            finally { Interlocked.Decrement(ref test.active); }
        }
    }

    private async Task<object?> QueryAsync(string sql, CancellationToken token)
    {
        await using var connection = business();
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(token);
    }

    private Task InitializeAsync(CancellationToken token) => QueryAsync($"""
        create table {accounts}(account_id int primary key, balance int not null);
        insert into {accounts} values (1,0),(2,0),(3,0),(4,0),(5,0),(6,0),(7,0),(8,0);
        create table {receipts}(job int primary key, cents int not null);
        """, token);

    private async Task WriteAsync(int job, int attempt, bool rollback, bool hold, CancellationToken token)
    {
        await using var connection = business();
        await connection.OpenAsync(token);
        await using var tx = await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        var cents = job * 5 + 25;
        command.CommandText = postgres
            ? $"insert into {receipts} values ({job},{cents}) on conflict do nothing"
            : $"""
              insert into {receipts} select {job},{cents} where not exists
                (select 1 from {receipts} with (updlock,holdlock) where job={job})
              """;
        var duplicate = await command.ExecuteNonQueryAsync(token) == 0;
        if (duplicate)
            Interlocked.Increment(ref duplicates);
        else
        {
            command.CommandText = $"update {accounts} set balance=balance+{cents} where account_id={job % 8 + 1}";
            Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        }
        if (hold) await Task.Delay(TimeSpan.FromMilliseconds(job % 5 == 0 ? 600 : 180), TimeProvider.System, token);
        if (rollback)
        {
            await tx.RollbackAsync(token);
            transactions.Enqueue((job, attempt, "rolled back"));
            Interlocked.Increment(ref rollbacks);
            throw new IOException("Injected rollback after the account update.");
        }
        await tx.CommitAsync(token);
        transactions.Enqueue((job, attempt, duplicate ? "deduplicated" : "committed"));
    }

    private static int VerifyDispatches(InstanceAuthority row, ActivityEvidence[] entered)
    {
        var withdrawn = 0;
        foreach (var unused in row.Activity.Values.Where(a => !a.EntryConfirmed))
        {
            Assert.True(unused.Residual && unused.OrdinaryExpired);
            Assert.NotNull(unused.FrozenUntil);
            Assert.Null(unused.Returned);
            Assert.Contains(entered, a => a.Dispatch.Attempt == unused.Dispatch.Attempt &&
                a.Dispatch.Operation == unused.Dispatch.Operation && a.Dispatch.Id != unused.Dispatch.Id);
            withdrawn++;
        }
        Assert.All(entered, a =>
        {
            Assert.NotNull(a.Returned);
            Assert.False(a.OrdinaryExpired);
        });
        return withdrawn;
    }

    private async Task CheckBankAsync(int jobs, int charges, CancellationToken token)
    {
        Assert.Equal(0, active);
        Assert.Equal(jobs, await QueryAsync($"select cast(count(*) as int) from {receipts}", token));
        Assert.Equal(jobs, await QueryAsync(
            $"select cast(count(*) as int) from {receipts} where job>=0 and job<{jobs} and cents=job*5+25", token));
        for (var i = 0; i < 8; i++)
            Assert.Equal(Enumerable.Range(0, jobs).Where(j => j % 8 == i).Sum(j => j * 5 + 25),
                await QueryAsync($"select balance from {accounts} where account_id={i + 1}", token));
        Assert.Equal(0, await QueryAsync($"select cast(count(*) as int) from {schema}.orcacore_ordinary_waits", token));
        var budget = await BudgetAsync(token);
        Assert.Equal(charges, budget.Charges.Length);
        TestContext.Current.TestOutputHelper!.WriteLine($"{provider.Name} {schema} jobs={jobs} charges={charges} peak={peak} " +
            $"rollbacks={rollbacks} duplicates={duplicates} outcomes=" +
            string.Join(",", metrics.GroupBy(x => x).Select(group => $"{group.Key}={group.Count()}")));
    }

    private async Task<OrdinaryBudget> BudgetAsync(CancellationToken token) =>
        JsonSerializer.Deserialize(Assert.IsType<string>(await QueryAsync(
            $"select payload from {schema}.orcacore_ordinary_budgets", token)), OrdinaryJson.Default.OrdinaryBudget)!;

    private static IInstanceAuthorityStore Authority(IServiceProvider host) =>
        (IInstanceAuthorityStore)host.GetRequiredService<IWorkflowEventStore>();

    private static ValueTask<InstanceAuthority> ReadAsync(IServiceProvider host, InstanceId id, CancellationToken token) =>
        Authority(host).UpdateAuthorityAsync(id.Value, (row, _) => row, token);

    // Distinguish a business retry from re-execution after a rejected result.
    // Each case has two real calls, one logical operation and one durable receipt.
    public async Task ReplayEvidenceAsync(CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        var token = limit.Token;
        using var listener = Listen();
        var admitted = new List<DateTimeOffset>();
        var withdrawn = 0;
        await InitializeAsync(token);
        await using var host = services(storePort)
            .AddSingleton(new Post(this, 0, token, loseReplyForJob: 1)).BuildServiceProvider();
        var initializer = host.GetServices<IHostedService>().Single(s => s.GetType().Assembly == provider.Assembly);
        await initializer.StartAsync(token);
        try
        {
            var store = host.GetRequiredService<IWorkflowEventStore>();
            var registry = new DurableDefinitionRegistry(host) { DistributedResources = Options(1).ExecutionResources };
            DurableWorkflowRuntime Runtime(IWorkflowEventStore events) =>
                new(new DurableCommandProcessor(events) { Definitions = registry }, registry, TimeProvider.System,
                    projectionStore: (IWorkflowProjectionStore)store);
            var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<int>(input => input).Then<Post>().UsingResource(resource).WithRetry(3)
                .End(s => s.Value).Build();
            var worker = Runtime(store);
            worker.RegisterDefinition(definition);
            var conflict = new InstanceOwnerTests.OrdinaryFaultStore(rejectCompletion: true) { Inner = store };
            for (var job = 0; job < 3; job++)
            {
                var first = job == 2 ? Runtime(conflict) : worker;
                var started = await first.StartOrGetAsync<int, int>($"replay-{job}",
                    definition.DefinitionId, definition.DefinitionVersion, job, token);
                var id = started.InstanceId;
                while (!entries.Any(e => e.Job == job))
                    await first.DriveAsync(id, DurableDriveMode.RequiredShared, token);
                var replacement = Runtime(store);
                while (!(await ReadAsync(host, id, token)).Terminal)
                    await replacement.DriveAsync(id, DurableDriveMode.RequiredShared, token);

                var row = await ReadAsync(host, id, token);
                var calls = entries.Where(e => e.Job == job).ToArray();
                Assert.Equal(new[] { 1, job == 2 ? 1 : 2 }, calls.Select(e => e.Attempt));
                Assert.Single(calls.Select(e => e.Operation).Distinct());
                var entered = row.Activity.Values.Where(e => e.EntryConfirmed).ToArray();
                Assert.Equal(2, entered.Length);
                Assert.Equal(2, entered.Select(e => e.Dispatch.Id).Distinct().Count());
                Assert.Equal(calls.Select(e => e.Attempt), entered.Select(e => e.Dispatch.Attempt).Order());
                Assert.Single(entered.Select(e => e.Dispatch.Operation).Distinct());
                withdrawn += VerifyDispatches(row, entered);
                admitted.AddRange(row.Activity.Values.Select(e => e.AdmittedAt!.Value));
                var history = await store.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);
                Assert.Single(history.OfType<WorkflowStepCompletedEvent>());
                Assert.Equal(WorkflowInstanceStatus.Completed, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
                Assert.Equal(1, rollbacks);
                Assert.Equal(job, duplicates);
                (int, string)[] expected = job switch
                {
                    0 => [(1, "rolled back"), (1, "IOException"), (2, "committed")],
                    1 => [(1, "committed"), (1, "IOException"), (2, "deduplicated")],
                    _ => [(1, "committed"), (1, "deduplicated")]
                };
                Assert.Equal(expected, transactions.Where(e => e.Job == job).Select(e => (e.Attempt, e.Outcome)));
                if (job == 2)
                {
                    // A conflict can be retried inline or on a later worker.
                    // The two dispatches must represent the same attempt.
                    var rejected = Assert.IsType<PhysicalDispatch>(conflict.RejectedDispatch);
                    Assert.Contains(entered, e => e.Dispatch == rejected);
                    var replay = Assert.Single(entered, e => e.Dispatch != rejected).Dispatch;
                    Assert.Equal((rejected.Operation, rejected.Attempt, rejected.Generation),
                        (replay.Operation, replay.Attempt, replay.Generation));
                }
            }
            // A charged authorization may retire before the body can enter.
            // Match every charge, including its admission time, to durable evidence.
            Assert.Equal(withdrawn, metrics.Count(x => x == "unentered"));
            var budget = await BudgetAsync(token);
            Assert.Equal(admitted.Order(), budget.Charges.Select(c => c.At).Order());
            await CheckBankAsync(3, 6 + withdrawn, token);
        }
        finally { await initializer.StopAsync(CancellationToken.None); }
    }

    public async Task ContentionAsync(CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromMinutes(6));
        var token = limit.Token;
        using var listener = Listen();
        await InitializeAsync(token);
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(input => input).Then<Post>().UsingResource(resource).WithRetry(3)
            .End(s => s.Value).Build();
        var firstFour = Signal();
        var hosts = new List<IHost>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var worker = i;
                var host = new HostBuilder().ConfigureServices((_, collection) =>
                {
                    foreach (var descriptor in services(storePort)) collection.Add(descriptor);
                    collection.AddSingleton(new Post(this, worker, token, firstFour: firstFour));
                    collection.AddOrcaCoreDurableEngine(Options(4)).AddWorkflow(definition);
                }).Build();
                hosts.Add(host);
                await host.StartAsync(token);
            }
            var handles = hosts.Select(h => h.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                .GetRequiredHandle(definition.Reference)).ToArray();
            var timer = Stopwatch.StartNew();
            var withdrawn = 0;
            foreach (var wave in Enumerable.Range(0, 64).Chunk(16))
            {
                await Task.WhenAll(wave.Select(async job =>
                {
                    var handle = (await handles[job % 3].StartOrGetAsync(job,
                        StartIdempotencyKey.Create($"posting-{job}"), token)).GetHandleOrThrow();
                    Assert.Equal(1, await handle.WaitForOutputAsync(token));
                    var row = await ReadAsync(hosts[0].Services, handle.InstanceId, token);
                    Assert.True(row.Terminal);
                    Assert.Null(row.OrdinaryWaits);
                    var expected = job % 9 == 0 ? 2 : 1;
                    var entered = row.Activity.Values.Where(a => a.EntryConfirmed).ToArray();
                    if (entered.Length != expected)
                    {
                        // A committed entry can still lose its result. Keep the body
                        // observations separate from the durable dispatch history.
                        var output = TestContext.Current.TestOutputHelper!;
                        output.WriteLine($"job={job} instance={handle.InstanceId} expected={expected} " +
                            $"calls={string.Join(", ", entries.Where(e => e.Job == job))} " +
                            $"transactions={string.Join(", ", transactions.Where(e => e.Job == job))} " +
                            $"observedRollbacks={rollbacks} observedDuplicates={duplicates}");
                        foreach (var item in row.Activity.Values)
                            output.WriteLine($"dispatch={item.Dispatch.Id} epoch={item.Dispatch.Grant.Epoch} " +
                                $"attempt={item.Dispatch.Attempt} operation={item.Dispatch.Operation} " +
                                $"entered={item.EntryConfirmed} returned={item.Returned:O} expired={item.OrdinaryExpired}");
                    }
                    Assert.Equal(expected, entered.Length);
                    Interlocked.Add(ref withdrawn, VerifyDispatches(row, entered));
                }));
                TestContext.Current.TestOutputHelper!.WriteLine($"wave={wave[0] / 16 + 1} elapsed={timer.Elapsed} entries={entries.Count} peak={peak}");
            }
            await CheckBankAsync(64, 72 + withdrawn, token);
            Assert.Equal(withdrawn, metrics.Count(x => x == "unentered"));
            Assert.Equal(4, peak);
            Assert.Equal(8, rollbacks);
            Assert.Equal(0, duplicates);
            Assert.Equal(3, entries.Select(x => x.Worker).Distinct().Count());
            Assert.Equal(64, entries.Select(x => x.Operation).Distinct().Count());
            Assert.Equal(72, entries.Count);
            Assert.Contains("Capacity", metrics);
        }
        finally
        {
            foreach (var host in hosts)
            {
                try { await host.StopAsync(CancellationToken.None); }
                finally { host.Dispose(); }
            }
        }
    }

    public async Task PartitionsAsync(CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromMinutes(4));
        var token = limit.Token;
        using var listener = Listen();
        await InitializeAsync(token);
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(input => input).Then<Post>().UsingResource(resource).End(s => s.Value).Build();
        var routes = Enumerable.Range(0, 3).Select(_ => new StoreRoute(storePort)).ToArray();
        var barriers = Enumerable.Range(0, 4).Select(_ => new Barrier()).ToArray();
        var workers = new List<ServiceProvider>();
        var visits = new List<Task>();
        var dispatches = new List<PhysicalDispatch>();
        try
        {
            // Use real worker registrations but drive only the selected worker at
            // each barrier. No test clock, alternate authority or fake renewal.
            for (var i = 0; i < 4; i++)
            {
                var collection = services(i == 3 ? storePort : routes[i].Port);
                collection.AddSingleton(new Post(this, i, token, barriers[i]));
                collection.AddOrcaCoreDurableEngine(Options(1)).AddWorkflow(definition);
                var worker = collection.BuildServiceProvider();
                workers.Add(worker);
                await worker.GetServices<IHostedService>().Single(s => s.GetType().Assembly == provider.Assembly)
                    .StartAsync(token);
                _ = worker.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
            }
            var peer = workers[3];
            var authority = Authority(peer);
            var runtime = peer.GetRequiredService<DurableWorkflowRuntime>();
            InstanceId? instance = null;
            for (var i = 0; i < 4; i++)
            {
                var barrier = barriers[i];
                var driver = workers[i].GetRequiredService<DurableWorkflowRuntime>();
                Task visit = instance is null
                    ? driver.StartOrGetAsync<int, int>("partition", definition.DefinitionId, definition.DefinitionVersion, 0, token)
                    : driver.DriveAsync(instance, DurableDriveMode.RequiredShared, token);
                visits.Add(visit);
                if (await Task.WhenAny(visit, barrier.Entered.Task).WaitAsync(token) == visit)
                {
                    await visit;
                    Assert.Fail($"Worker {i} returned before entering the downstream call.");
                }
                instance ??= await barrier.Entered.Task;
                Assert.Equal(instance, await barrier.Entered.Task);
                var row = await ReadAsync(peer, instance, token);
                var current = Assert.Single(row.Activity.Values, a => a.EntryConfirmed &&
                    a.Returned is null && a.OrdinaryUntil > row.Floor);
                var dispatch = current.Dispatch;
                dispatches.Add(dispatch);
                Assert.Equal(1, dispatch.Attempt);
                Assert.Equal(i + 1, dispatches.DistinctBy(d => d.Grant.Boot).Count());
                var snapshot = await BudgetAsync(token);
                Assert.Equal(dispatch.Id, Assert.Single(snapshot.Active).Dispatch.Id);
                Assert.Equal(i + 1, snapshot.Charges.Length);
                TestContext.Current.TestOutputHelper!.WriteLine($"worker={i} instance={instance} boot={dispatch.Grant.Boot} " +
                    $"epoch={dispatch.Grant.Epoch} dispatch={dispatch.Id} admitted={current.AdmittedAt:O}");
                if (i < routes.Length)
                {
                    routes[i].Disconnect();
                    await barrier.Cancelled.Task.WaitAsync(token);
                }
                barrier.Submit.SetResult();
                await barrier.Submitted.Task.WaitAsync(token);
                Assert.Equal(1, await QueryAsync($"select cast(count(*) as int) from {receipts}", token));
                if (i == 3) break;

                // No takeover while the last confirmed grant is live. Wait for
                // database time to pass both horizons, without writing either.
                var cut = await ReadAsync(peer, instance, token);
                var until = cut.Activity[dispatch.Id].OrdinaryUntil;
                Assert.True(until > cut.Floor);
                await runtime.DriveAsync(instance, DurableDriveMode.Opportunistic, token);
                Assert.Equal(i + 1, entries.Count);
                var horizon = cut.Until > until ? cut.Until : until;
                while (await authority.UtcNowAsync(token) < horizon) await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, token);
                Assert.Equal(until, (await ReadAsync(peer, instance, token)).Activity[dispatch.Id].OrdinaryUntil);
            }

            Assert.Equal(4, active);
            Assert.Equal(3, duplicates);
            Assert.Single(entries.Select(e => e.Operation).Distinct());
            var id = instance!;
            for (var i = 2; i >= 0; i--)
            {
                routes[i].Reconnect();
                var former = dispatches[i];
                await Authority(workers[i]).UpdateAuthorityAsync(id.Value, (row, now) =>
                {
                    Assert.Null(row.Renew(former.Grant, now));
                    Assert.False(row.ObserveActivity(former, now));
                    Assert.True(row.IsCurrent(dispatches[3]));
                    return true;
                }, token);
                barriers[i].Return.SetResult();
                try { await visits[i].WaitAsync(token); }
                catch (InvalidOperationException ex) when (ex.Message == "Step activity observation failed." &&
                    ex.InnerException is not null) { }
                var after = await ReadAsync(peer, id, token);
                Assert.False(after.Terminal);
                Assert.NotNull(after.Activity[former.Id].Returned);
                Assert.True(after.Activity[former.Id].OrdinaryExpired);
                Assert.True(after.IsCurrent(dispatches[3]));
                Assert.Equal(dispatches[3].Id, Assert.Single((await BudgetAsync(token)).Active).Dispatch.Id);
                TestContext.Current.TestOutputHelper!.WriteLine($"restored={i} stale_return={after.Activity[former.Id].Returned:O}");
            }
            // Prove a late receipt cannot let a competing job consume the live slot.
            var other = await runtime.StartOrGetAsync<int, int>("successor", definition.DefinitionId,
                definition.DefinitionVersion, 1, token);
            Assert.Single((await ReadAsync(peer, other.InstanceId, token)).OrdinaryWaits!.Values);
            Assert.Equal(4, entries.Count);
            barriers[3].Return.SetResult();
            await visits[3].WaitAsync(token);
            await runtime.DriveAsync(other.InstanceId, DurableDriveMode.RequiredShared, token);
            var handle = peer.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
            var original = (await handle.StartOrGetAsync(0, StartIdempotencyKey.Create("partition"), token)).GetHandleOrThrow();
            Assert.Equal(id, original.InstanceId);
            Assert.Equal(4, await original.WaitForOutputAsync(token));
            foreach (var key in new[] { id, other.InstanceId })
            {
                var final = await ReadAsync(peer, key, token);
                Assert.True(final.Terminal);
                Assert.Null(final.OrdinaryWaits);
                Assert.All(final.Activity.Values, a => Assert.NotNull(a.Returned));
                var history = await peer.GetRequiredService<IWorkflowEventStore>()
                    .LoadTailAsync(new WorkflowStreamId(key), StreamVersion.Empty, token);
                Assert.Equal(WorkflowInstanceStatus.Completed, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
            }
            Assert.Equal(3, metrics.Count(x => x == "activity_uncertain"));
            Assert.Equal(3, metrics.Count(x => x == "owner_renewal_uncertain"));
            Assert.Equal(3, metrics.Count(x => x == "possible_overlap"));
            await CheckBankAsync(2, 5, token);
        }
        finally
        {
            await limit.CancelAsync();
            foreach (var route in routes) route.Reconnect();
            foreach (var visit in visits)
                try { await visit; } catch when (token.IsCancellationRequested) { }
            foreach (var worker in workers) await worker.DisposeAsync();
            foreach (var route in routes) await route.DisposeAsync();
        }
    }

    // A loopback-only route to this fixture's published DB port. A cut closes
    // existing pooled streams AND rejects new ones until explicitly restored.
    private sealed class StoreRoute : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly CancellationTokenSource cut = new();
        private readonly Task pump;
        private volatile bool restored;

        internal StoreRoute(int port)
        {
            listener.Start();
            pump = AcceptAsync(port);
        }

        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        internal void Disconnect() => cut.Cancel();
        internal void Reconnect() => restored = true;

        private async Task AcceptAsync(int port)
        {
            var sessions = new List<Task>();
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(stop.Token);
                    sessions.Add(ForwardAsync(client, port, restored ? stop.Token : cut.Token));
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { await Task.WhenAll(sessions); }
        }

        private static async Task ForwardAsync(TcpClient client, int port, CancellationToken token)
        {
            using var source = client;
            using var target = new TcpClient();
            using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                if (token.IsCancellationRequested) return;
                source.NoDelay = target.NoDelay = true;
                await target.ConnectAsync(IPAddress.Loopback, port, token);
                var outbound = source.GetStream().CopyToAsync(target.GetStream(), session.Token);
                var inbound = target.GetStream().CopyToAsync(source.GetStream(), session.Token);
                await Task.WhenAny(outbound, inbound);
                await session.CancelAsync();
                await Task.WhenAll(outbound, inbound);
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested) { }
            catch (IOException) { }
            catch (SocketException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await cut.CancelAsync();
            await stop.CancelAsync();
            try { await pump; }
            finally { listener.Stop(); stop.Dispose(); cut.Dispose(); }
        }
    }
}
