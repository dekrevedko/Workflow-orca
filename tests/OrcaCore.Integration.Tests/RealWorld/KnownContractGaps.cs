using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

// Each test states the documented contract and fails today. The skip reason is the open issue.
// Set ORCACORE_RUN_KNOWN_GAPS=1 to run them, and remove the skip when the issue is fixed.
[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class KnownContractGaps(ScenarioDatabase database) : IClassFixture<ScenarioDatabase>
{
    private const string Issue = "https://github.com/dekrevedko/Workflow-orca/issues/";
    private static readonly WorkflowEventContract<string> Notice =
        WorkflowEventContract<string>.Create(EventName.Create("notice"), EventContractVersion.Initial);
    private static readonly ResourcePoolName Bay = ResourcePoolName.Create("bay");

    public static bool Enabled => Environment.GetEnvironmentVariable("ORCACORE_RUN_KNOWN_GAPS") == "1";

    public sealed record Job(string Id, int Done = 0, string Note = "");

    // What the step under test does, and how often it ran.
    public sealed class Bench
    {
        private int entered;
        private int running;
        private int peak;

        public Func<StepContext<Job>, CancellationToken, Task> Work { get; init; } = (_, _) => Task.CompletedTask;
        public int Entered => Volatile.Read(ref entered);
        public int Peak => Volatile.Read(ref peak);

        internal async Task RunAsync(StepContext<Job> context, CancellationToken token)
        {
            Interlocked.Increment(ref entered);
            var now = Interlocked.Increment(ref running);
            lock (this) peak = Math.Max(peak, now);
            try { await Work(context, token); }
            finally { Interlocked.Decrement(ref running); }
        }
    }

    public sealed class Operate(Bench bench) : IStep<Job>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Job> context, CancellationToken token)
        {
            await bench.RunAsync(context, token);
            context.ReplaceState(context.State with { Done = context.State.Done + 1 });
            return new StepResult.Completed();
        }
    }

    public sealed class Pick : IStep<(string Sku, int Quantity)>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<(string Sku, int Quantity)> context, CancellationToken token) =>
            new(new StepResult.Completed());
    }

    [Fact(Skip = Issue + "77", SkipUnless = nameof(Enabled))]
    public async Task LoadingBaysStayUsableWithTwoWorkers()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var bench = new Bench { Work = (_, token) => Scenario.Takes(100, token) };
        var load = Durable().AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Bay, 1)), bay => bay.Then<Operate>())
            .End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, bench, engine => engine.AddWorkflow(load), count: 2);

        var trucks = await Task.WhenAll(Enumerable.Range(0, 30).Select(n => workers[n].StartAsync(load, $"truck-{n}", $"truck-{n}", ct)));
        foreach (var truck in trucks) Assert.Equal(1, await truck.WaitForOutputAsync(ct));
        Assert.InRange(bench.Peak, 1, 2);
    }

    [Fact(Skip = Issue + "103", SkipUnless = nameof(Enabled))]
    public async Task ReportThatTakesSecondsIsRenderedOnce()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var bench = new Bench { Work = (_, token) => Scenario.Takes(3000, token) };
        var report = Durable().Then<Operate>().End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, bench, engine => engine.AddWorkflow(report));

        Assert.Equal(1, await (await workers[0].StartAsync(report, "annual", "annual", ct)).WaitForOutputAsync(ct));
        Assert.Equal(1, bench.Entered);
    }

    [Fact(Skip = Issue + "103", SkipUnless = nameof(Enabled))]
    public async Task DeclinedChargeWithoutRetriesIsNotSentAgain()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var calls = 0;
        var bench = new Bench
        {
            Work = async (_, token) =>
            {
                var call = Interlocked.Increment(ref calls);
                await Scenario.Takes(2500, token);
                if (call == 1) throw new IOException("Card declined.");
            }
        };
        var charge = Durable().Then<Operate>().WithRetry(1).End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, bench, engine => engine.AddWorkflow(charge));

        var (_, snapshot) = await (await workers[0].StartAsync(charge, "card", "card", ct)).SettleAsync(ct);
        Assert.Equal((WorkflowInstanceStatus.Failed, 1), (snapshot.Status, bench.Entered));
    }

    [Fact(Skip = Issue + "104", SkipUnless = nameof(Enabled))]
    public async Task OldWorkerLeavesJobsOfTheNewVersionToItsPeer()
    {
        using var budget = Scenario.Budget(60);
        var ct = budget.Token;
        var id = DefinitionId.New();
        var oldVersion = Workflow.Durable<Job>(id, DefinitionVersion.Initial).Init<string>(job => new Job(job)).Then<Operate>().End(s => s.Value.Done).Build();
        var newVersion = Workflow.Durable<Job>(id, new DefinitionVersion(2)).Init<string>(job => new Job(job))
            .Delay(TimeSpan.FromSeconds(1)).Then<Operate>().Delay(TimeSpan.FromSeconds(1)).Then<Operate>().End(s => s.Value.Done).Build();
        var connection = await database.CreateAsync(ct);
        await using var outdated = new WorkerGroup(connection, engine => engine.AddWorkflow(oldVersion)) { Services = Steps(new Bench()) };
        await using var current = new WorkerGroup(connection, engine => engine.AddWorkflow(newVersion)) { Services = Steps(new Bench()) };
        await current.AddAsync(ct);
        await outdated.AddAsync(ct);

        var jobs = await Task.WhenAll(Enumerable.Range(0, 12).Select(n => current[0].StartAsync(newVersion, $"job-{n}", $"job-{n}", ct)));
        foreach (var job in jobs) Assert.Equal(2, await job.WaitForOutputAsync(ct));
    }

    [Fact(Skip = Issue + "109", SkipUnless = nameof(Enabled))]
    public async Task BrokenDecisionFailsADurableWorkflow()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var route = Durable().Then<Operate>().If(_ => throw new InvalidOperationException("Unknown region."), yes => yes.Then<Operate>())
            .End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, new Bench(), engine => engine.AddWorkflow(route));

        // The start call may surface the exception. The persisted workflow must still settle.
        WorkflowInstanceHandle<int>? job = null;
        await Scenario.Eventually(async () =>
        {
            try { job = await workers[0].StartAsync(route, "job", "job", ct); }
            catch (System.Reflection.TargetInvocationException) { return false; }
            return true;
        }, ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, (await job!.SettleAsync(ct)).Snapshot.Status);
    }

    [Fact(Skip = Issue + "110", SkipUnless = nameof(Enabled))]
    public async Task BrokenDecisionAfterADelayFailsAnEphemeralWorkflow()
    {
        using var budget = Scenario.Budget(10);
        var ct = budget.Token;
        using var host = Local(new Bench());
        await host.StartAsync(ct);
        var route = host.Registry().Register(Ephemeral().Delay(TimeSpan.FromMilliseconds(50))
            .If(_ => throw new InvalidOperationException("Unknown region."), yes => yes.Then<Operate>()).End(s => s.Value.Done).Build()).GetHandleOrThrow();

        var job = (await route.StartOrGetAsync("job", StartIdempotencyKey.Create("job"), ct)).GetHandleOrThrow();
        Assert.Equal(WorkflowInstanceStatus.Failed, (await job.SettleAsync(ct)).Snapshot.Status);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact(Skip = Issue + "111", SkipUnless = nameof(Enabled))]
    public async Task ErrorTextFromALegacySystemStillFailsTheWorkflow()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var bench = new Bench { Work = (_, _) => throw new IOException("Mainframe said: \0 END") };
        var import = Durable().Then<Operate>().WithRetry(1).End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, bench, engine => engine.AddWorkflow(import));

        WorkflowInstanceHandle<int>? job = null;
        await Scenario.Eventually(async () =>
        {
            try { job = await workers[0].StartAsync(import, "import", "import", ct); }
            catch (Npgsql.PostgresException) { return false; }
            catch (InvalidOperationException) { return false; }
            return true;
        }, ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, (await job!.SettleAsync(ct)).Snapshot.Status);
        Assert.Equal(1, bench.Entered);
    }

    [Fact(Skip = Issue + "112", SkipUnless = nameof(Enabled))]
    public async Task QuarterlyReminderCanWaitNinetyDays()
    {
        using var budget = Scenario.Budget(15);
        var ct = budget.Token;
        using var host = Local(new Bench());
        await host.StartAsync(ct);
        var reminder = Ephemeral().Delay(TimeSpan.FromDays(90)).End(s => s.Value.Done).TryBuild();
        if (!reminder.TryGetValue(out var definition)) return; // Rejecting the duration when the workflow is built is also a valid contract.

        var job = (await host.Registry().Register(definition!).GetHandleOrThrow().StartOrGetAsync("job", StartIdempotencyKey.Create("job"), ct)).GetHandleOrThrow();
        Assert.Equal(WorkflowInstanceStatus.Waiting, (await job.GetSnapshotAsync(ct)).Status);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact(Skip = Issue + "114", SkipUnless = nameof(Enabled))]
    public async Task OrderLinesWrittenAsTuplesKeepTheirValues()
    {
        using var budget = Scenario.Budget(15);
        var ct = budget.Token;
        (string Sku, int Quantity)[] lines = [("bolt", 4), ("nut", 9)];
        using var host = Local(new Bench());
        await host.StartAsync(ct);
        var pick = host.Registry().Register(Ephemeral().ForEach<(string Sku, int Quantity), (string Sku, int Quantity), int>(
                _ => lines, ForEachOptions.Create(5, 2), line => line.Item, line => line.Then<Pick>().Return(s => s.Value.Quantity))
            .WhenAll((s, picked) => s.Value with { Done = picked.Sum(line => line.Result) }).End(s => s.Value.Done).Build()).GetHandleOrThrow();

        var order = (await pick.StartOrGetAsync("order", StartIdempotencyKey.Create("order"), ct)).GetHandleOrThrow();
        Assert.Equal(13, await order.WaitForOutputAsync(ct));
        await host.StopAsync(CancellationToken.None);
    }

    [Fact(Skip = Issue + "115", SkipUnless = nameof(Enabled))]
    public async Task InvoiceBatchesFinishAfterAWorkerDrainsMidRun()
    {
        using var budget = Scenario.Budget(60);
        var ct = budget.Token;
        var bench = new Bench
        {
            Work = async (context, token) =>
            {
                await Scenario.Takes(20, token);
                if (context.Execution.AttemptNumber == 1) throw new IOException("Ledger is busy.");
            }
        };
        var batch = Durable().ForEach<int, Job, int>(_ => Enumerable.Range(0, 24).ToArray(), ForEachOptions.Create(24, 4), line => new Job("line", line.Item),
                line => line.Then<Operate>().WithRetry(3, TimeSpan.FromMilliseconds(100)).Return(s => s.Value.Done - 1))
            .WhenAll((s, lines) => s.Value with { Done = lines.Sum(line => line.Result) }).End(s => s.Value.Done).Build();
        var connection = await database.CreateAsync(ct);
        await using var workers = new WorkerGroup(connection, engine => engine.AddWorkflow(batch)) { Services = Steps(bench) };
        await workers.AddAsync(ct);

        var batches = await Task.WhenAll(Enumerable.Range(0, 6).Select(n => workers[n].StartAsync(batch, $"batch-{n}", $"batch-{n}", ct)));
        // Stop the only worker while it holds a batch of due timers.
        await using (var source = Npgsql.NpgsqlDataSource.Create(connection))
        await using (var claimed = source.CreateCommand("SELECT count(*) FROM orcacore_timers WHERE claimed"))
        {
            while ((long)(await claimed.ExecuteScalarAsync(ct))! < 2) await Scenario.Takes(2, ct);
        }
        await workers.StopAsync(workers[0]);
        await workers.AddAsync(ct);

        foreach (var started in batches)
        {
            var reopened = await workers[0].Registry().GetRequiredHandle(batch.Reference).GetInstanceAsync(started.InstanceId, ct);
            Assert.Equal(276, await reopened.WaitForOutputAsync(ct));
        }
    }

    [Fact(Skip = Issue + "118", SkipUnless = nameof(Enabled))]
    public async Task LongExportStopsAtItsDeadline()
    {
        using var budget = Scenario.Budget(20);
        var ct = budget.Token;
        var bench = new Bench { Work = (_, token) => Scenario.Takes(200, token) };
        using var host = Local(bench);
        await host.StartAsync(ct);
        var export = host.Registry().Register(Ephemeral().CompleteWithin(TimeSpan.FromSeconds(1))
            .While(s => s.Value.Done < 20, page => page.Then<Operate>()).End(s => s.Value.Done).Build()).GetHandleOrThrow();

        var job = (await export.StartOrGetAsync("export", StartIdempotencyKey.Create("export"), ct)).GetHandleOrThrow();
        var (_, snapshot) = await job.SettleAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, snapshot.Status);
        Assert.InRange(bench.Entered, 1, 10);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact(Skip = Issue + "119", SkipUnless = nameof(Enabled))]
    public async Task OneSlowReminderDoesNotDelayTheOthers()
    {
        using var budget = Scenario.Budget(30);
        var ct = budget.Token;
        // The slow reminder finishes only after every other reminder has gone out.
        var others = new CountdownEvent(5);
        var bench = new Bench
        {
            Work = async (context, _) =>
            {
                if (context.State.Id != "slow") others.Signal();
                else await Scenario.Eventually(() => Task.FromResult(others.IsSet), ct);
            }
        };
        using var host = Local(bench);
        await host.StartAsync(ct);
        var remind = host.Registry().Register(Ephemeral().Delay(TimeSpan.FromMilliseconds(200)).Then<Operate>().End(s => s.Value.Done).Build()).GetHandleOrThrow();

        var slow = (await remind.StartOrGetAsync("slow", StartIdempotencyKey.Create("slow"), ct)).GetHandleOrThrow();
        for (var n = 0; n < 5; n++) await remind.StartOrGetAsync($"reminder-{n}", StartIdempotencyKey.Create($"reminder-{n}"), ct);
        Assert.Equal(1, await slow.WaitForOutputAsync(ct));
        await host.StopAsync(CancellationToken.None);
    }

    [Fact(Skip = Issue + "120", SkipUnless = nameof(Enabled))]
    public async Task RecallReachesEveryJobAlreadyWaitingForIt()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var watch = Durable().Wait(Notice, _ => CorrelationId.Create("recall"), TimeSpan.FromMinutes(1)).End(s => s.Value.Id).Build();
        await using var workers = await Workers(ct, new Bench(), engine => engine.AddWorkflow(watch), count: 2);

        var jobs = new List<WorkflowInstanceHandle<string>>();
        for (var n = 0; n < 4; n++) jobs.Add(await workers[n].StartAsync(watch, $"job-{n}", $"job-{n}", ct));
        await workers[0].SendAsync(Notice, "recall-1", "recall", new WorkflowEventRoute.DefinitionFanout(watch.DefinitionId), "stop", ct);

        for (var n = 0; n < 4; n++) Assert.Equal($"job-{n}", await jobs[n].WaitForOutputAsync(ct));
    }

    private static DurableWorkflowBuilder<string, Job> Durable() =>
        Workflow.Durable<Job>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Job(id));

    private static EphemeralWorkflowBuilder<string, Job> Ephemeral() =>
        Workflow.Ephemeral<Job>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Job(id));

    private static Action<IServiceCollection> Steps(Bench bench) => services => services.AddSingleton(bench).AddTransient<Operate>();

    private static IHost Local(Bench bench)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(bench).AddTransient<Operate>().AddTransient<Pick>();
        builder.Services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            TransientPools = []
        });
        return builder.Build();
    }

    private async Task<WorkerGroup> Workers(CancellationToken token, Bench bench, Action<OrcaCoreDurableEngineBuilder> workflows, int count = 1)
    {
        var workers = new WorkerGroup(await database.CreateAsync(token), workflows)
        {
            Services = Steps(bench),
            Pools = [DurableResourcePoolDefinition.Create(Bay, 2, TimeSpan.FromMinutes(1))]
        };
        for (var n = 0; n < count; n++) await workers.AddAsync(token);
        return workers;
    }
}
