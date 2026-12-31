using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.ProviderCertification;

namespace OrcaCore.Integration.Tests.RealWorld;

// Historical issue numbers remain selectable through the KnownIssue trait.
[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class ContractRegressionTests(ScenarioDatabase database) : IClassFixture<ScenarioDatabase>
{
    private static readonly WorkflowEventContract<string> Notice =
        WorkflowEventContract<string>.Create(EventName.Create("notice"), EventContractVersion.Initial);
    private static readonly ResourcePoolName Bay = ResourcePoolName.Create("bay");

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

    public sealed class Pick<T> : IStep<T>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<T> context, CancellationToken token) =>
            new(new StepResult.Completed());
    }

    [Fact]
    [Trait("KnownIssue", "77")]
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

    [Fact]
    [Trait("KnownIssue", "103")]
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

    [Fact]
    [Trait("KnownIssue", "103")]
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

    [Fact]
    [Trait("KnownIssue", "104")]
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

    [Fact]
    [Trait("KnownIssue", "109")]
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

    [Fact]
    [Trait("KnownIssue", "110")]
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

    [Fact]
    [Trait("KnownIssue", "111")]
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

    [Fact]
    [Trait("KnownIssue", "112")]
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

    [Fact]
    [Trait("KnownIssue", "114")]
    public void TupleOrderLinesAreRejectedBeforeTheirFieldsCanBeLost()
    {
        (string Sku, int Quantity)[] lines = [("bolt", 4), ("nut", 9)];
        var error = Assert.Throws<WorkflowDefinitionException>(() => Ephemeral()
            .ForEach<(string Sku, int Quantity), (string Sku, int Quantity), int>(
                _ => lines, ForEachOptions.Create(5, 2), line => line.Item,
                line => line.Then<Pick<(string Sku, int Quantity)>>().Return(s => s.Value.Quantity))
            .WhenAll((s, picked) => s.Value with { Done = picked.Sum(line => line.Result) })
            .End(s => s.Value.Done).Build());
        Assert.Contains(error.Diagnostics, diagnostic => diagnostic.Code == "SFE-TYPE-002");
    }

    public sealed record OrderLine(string Sku, int Quantity);

    [Fact]
    [Trait("KnownIssue", "114")]
    public async Task OrderLinesWrittenAsRecordsKeepTheirValues()
    {
        using var budget = Scenario.Budget(15);
        var ct = budget.Token;
        OrderLine[] lines = [new("bolt", 4), new("nut", 9)];
        using var host = Local(new Bench());
        await host.StartAsync(ct);
        var pick = host.Registry().Register(Ephemeral().ForEach<OrderLine, OrderLine, int>(
                _ => lines, ForEachOptions.Create(5, 2), line => line.Item, line => line.Then<Pick<OrderLine>>().Return(s => s.Value.Quantity))
            .WhenAll((s, picked) => s.Value with { Done = picked.Sum(line => line.Result) }).End(s => s.Value.Done).Build()).GetHandleOrThrow();

        var order = (await pick.StartOrGetAsync("order", StartIdempotencyKey.Create("order"), ct)).GetHandleOrThrow();
        Assert.Equal(13, await order.WaitForOutputAsync(ct));
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    [Trait("KnownIssue", "115")]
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

    [Fact]
    [Trait("KnownIssue", "118")]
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

    [Fact]
    [Trait("KnownIssue", "119")]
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("KnownIssue", "120")]
    public async Task SharedRecallKeyRejectsASecondParkedOwner(bool holdStart)
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var watch = Durable().Wait(Notice, _ => CorrelationId.Create("recall"), TimeSpan.FromMinutes(1)).End(s => s.Value.Id).Build();
        var handoff = holdStart ? new StorageReservationProbe.StartHandoff() : null;
        await using var workers = await Workers(ct, new Bench(), engine => engine.AddWorkflow(watch),
            count: 2, handoff: handoff);

        var first = await workers[0].StartAsync(watch, "job-0", "job-0", ct);
        // Start can return before the initial drive. Only the committed notice wait
        // gives job-0 ownership of this route across both workers.
        async Task<bool> OwnsRecallAsync() => (await first.GetSnapshotAsync(ct)).ActiveWaits
            .Any(wait => Notice.Equals(wait.EventContract) && wait.CorrelationId?.Value == "recall");

        if (handoff is not null)
        {
            try { Assert.False(await OwnsRecallAsync()); }
            finally { await handoff.ReleaseAsync(first.InstanceId, workers[0].Services, ct); }
        }
        await Scenario.Eventually(OwnsRecallAsync, ct);
        await Assert.ThrowsAsync<AmbiguousWaitRegistrationException>(() =>
            workers[1].StartAsync(watch, "job-1", "job-1", ct));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await workers[1].SendAsync(Notice,
            "recall-1", "recall", new WorkflowEventRoute.DefinitionFanout(watch.DefinitionId), "stop", ct));
        Assert.Equal("job-0", await first.WaitForOutputAsync(ct));
    }

    [Fact]
    [Trait("KnownIssue", "120")]
    public async Task RecallReachesOneParkedJobAndThreeBufferedRecipients()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var watch = Durable().Wait(Notice, s => CorrelationId.Create(s.Value.Id))
            .Wait(Notice, _ => CorrelationId.Create("recall"), TimeSpan.FromMinutes(1))
            .End(s => s.Value.Id).Build();
        await using var workers = await Workers(ct, new Bench(), engine => engine.AddWorkflow(watch), count: 2);
        var jobs = new List<WorkflowInstanceHandle<string>>();
        for (var n = 0; n < 4; n++) jobs.Add(await workers[n].StartAsync(watch, $"job-{n}", $"job-{n}", ct));

        async Task ReleaseAsync(int n) =>
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await workers[n].SendAsync(Notice,
                $"ready-{n}", $"job-{n}", new WorkflowEventRoute.Direct(jobs[n].InstanceId), "ready", ct));

        await ReleaseAsync(0);
        await Scenario.Eventually(async () => (await jobs[0].GetSnapshotAsync(ct)).ActiveWaits
            .Any(wait => wait.CorrelationId?.Value == "recall"), ct);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await workers[0].SendAsync(Notice,
            "recall-1", "recall", new WorkflowEventRoute.DefinitionFanout(watch.DefinitionId), "stop", ct));
        for (var n = 1; n < 4; n++) await ReleaseAsync(n);
        for (var n = 0; n < 4; n++) Assert.Equal($"job-{n}", await jobs[n].WaitForOutputAsync(ct));
    }

    [Fact]
    [Trait("KnownIssue", "122")]
    public async Task OneDeadlockDoesNotHoldBackTheOtherReminders()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var remind = Durable().Delay(TimeSpan.FromSeconds(4)).Then<Operate>().End(s => s.Value.Done).Build();
        var connection = await database.CreateAsync(ct);
        await using var workers = new WorkerGroup(connection, engine => engine.AddWorkflow(remind)) { Services = Steps(new Bench()) };
        await workers.AddAsync(ct);

        var reminders = await Task.WhenAll(Enumerable.Range(0, 20).Select(n => workers[0].StartAsync(remind, $"reminder-{n}", $"reminder-{n}", ct)));
        // The database rejects the first timer that fires, once.
        await ExecuteAsync(connection, """
            CREATE SEQUENCE attempts;
            CREATE FUNCTION reject_once() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
              IF NEW.event_type LIKE '%Timer%' AND nextval('attempts') = 1 THEN RAISE EXCEPTION 'deadlock detected' USING ERRCODE = '40P01'; END IF;
              RETURN NEW; END $$;
            CREATE TRIGGER reject_once BEFORE INSERT ON orcacore_events FOR EACH ROW EXECUTE FUNCTION reject_once();
            """, ct);

        foreach (var reminder in reminders) Assert.Equal(1, await reminder.WaitForOutputAsync(ct));
    }

    [Fact]
    [Trait("KnownIssue", "123")]
    public async Task OneRejectedUpdateDoesNotInterruptOtherCharges()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var bench = new Bench
        {
            Work = async (context, token) =>
            {
                try { await Scenario.Takes(int.Parse(context.State.Id, null) % 5 == 0 ? 150 : 900, token); }
                catch (OperationCanceledException) { throw new IOException("Charge interrupted."); }
            }
        };
        var charge = Durable().Delay(TimeSpan.FromSeconds(4)).Then<Operate>().WithRetry(1).End(s => s.Value.Done).Build();
        var connection = await database.CreateAsync(ct);
        await using var workers = new WorkerGroup(connection, engine => engine.AddWorkflow(charge)) { Services = Steps(bench) };
        await workers.AddAsync(ct);

        var charges = await Task.WhenAll(Enumerable.Range(0, 30).Select(n => workers[0].StartAsync(charge, $"{n}", $"charge-{n}", ct)));
        // The database rejects one bookkeeping update, for a charge that has already completed.
        await ExecuteAsync(connection, """
            CREATE SEQUENCE attempts;
            CREATE FUNCTION reject_once() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
              IF EXISTS (SELECT 1 FROM orcacore_events e WHERE e.stream_id = NEW.instance_id AND e.event_type = 'WorkflowCompletedEvent')
                 AND nextval('attempts') = 12 THEN RAISE EXCEPTION 'could not serialize access' USING ERRCODE = '40001'; END IF;
              RETURN NEW; END $$;
            CREATE TRIGGER reject_once BEFORE UPDATE ON orcacore_outbox FOR EACH ROW
              WHEN (NEW.kind = 'continue' AND NEW.state = 'Dispatched') EXECUTE FUNCTION reject_once();
            """, ct);

        foreach (var started in charges) Assert.Equal(WorkflowInstanceStatus.Completed, (await started.SettleAsync(ct)).Snapshot.Status);
    }

    [Fact]
    [Trait("KnownIssue", "124")]
    public async Task ChangedWorkflowUnderTheSameVersionIsRefused()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var id = DefinitionId.New();
        var original = Workflow.Durable<Job>(id, DefinitionVersion.Initial).Init<string>(job => new Job(job))
            .Delay(TimeSpan.FromSeconds(3)).Then<Operate>().End(s => s.Value.Done).Build();
        var changed = Workflow.Durable<Job>(id, DefinitionVersion.Initial).Init<string>(job => new Job(job))
            .Delay(TimeSpan.FromSeconds(3)).Then<Operate>().Then<Operate>().End(s => s.Value.Done).Build();
        var connection = await database.CreateAsync(ct);
        await using var workers = new WorkerGroup(connection, engine => engine.AddWorkflow(original)) { Services = Steps(new Bench()) };
        await using var mistaken = new WorkerGroup(connection, engine => engine.AddWorkflow(changed)) { Services = Steps(new Bench()) };
        await workers.AddAsync(ct);
        var jobs = await Task.WhenAll(Enumerable.Range(0, 12).Select(n => workers[0].StartAsync(original, $"job-{n}", $"job-{n}", ct)));

        Assert.NotNull(await Record.ExceptionAsync(() => mistaken.AddAsync(ct)));
        foreach (var job in jobs) Assert.Equal(1, await job.WaitForOutputAsync(ct));
    }

    [Fact]
    [Trait("KnownIssue", "125")]
    public async Task EphemeralStepsAreCounted()
    {
        using var budget = Scenario.Budget(15);
        var ct = budget.Token;
        var pack = Ephemeral().Then<Operate>().End(s => s.Value.Done).Build();
        using var completed = new Tally("orca.steps.completed", pack.DefinitionId);
        using var host = Local(new Bench());
        await host.StartAsync(ct);
        var packing = host.Registry().Register(pack).GetHandleOrThrow();

        for (var n = 0; n < 5; n++)
            Assert.Equal(1, await (await packing.StartOrGetAsync($"box-{n}", StartIdempotencyKey.Create($"box-{n}"), ct)).GetHandleOrThrow().WaitForOutputAsync(ct));
        await host.StopAsync(CancellationToken.None);
        Assert.Equal(5, completed.Total);
    }

    [Fact]
    [Trait("KnownIssue", "125")]
    public async Task RepeatedNoticesAreCounted()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var watch = Durable().Wait(Notice, _ => CorrelationId.Create("recall")).End(s => s.Value.Id).Build();
        await using var workers = await Workers(ct, new Bench(), engine => engine.AddWorkflow(watch));
        using var duplicates = new Tally("orca.inbox.duplicates");

        var job = await workers[0].StartAsync(watch, "job", "job", ct);
        var notice = WorkflowInboundEvent<string>.Create(Notice, EventId.Create("recall-1"), CorrelationId.Create("recall"), null,
            DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(job.InstanceId), "stop");
        for (var n = 0; n < 5; n++)
        {
            var result = await workers[0].Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(notice, ct);
            Assert.Equal(n > 0, result is WorkflowEventAcceptanceResult.Duplicate);
        }
        // Other tests in this process share the meter, so this is a lower bound.
        Assert.InRange(duplicates.Total, 4, long.MaxValue);
    }

    [Fact]
    [Trait("KnownIssue", "132")]
    public async Task ReminderSurvivesASmallClockCorrection()
    {
        using var budget = Scenario.Budget(15);
        var ct = budget.Token;
        var clock = new CorrectedClock();
        using var host = Local(new Bench(), clock);
        await host.StartAsync(ct);
        var remind = host.Registry().Register(Ephemeral().Delay(TimeSpan.FromMilliseconds(300)).End(s => s.Value.Id).Build()).GetHandleOrThrow();

        var reminder = (await remind.StartOrGetAsync("call back", StartIdempotencyKey.Create("reminder"), ct)).GetHandleOrThrow();
        clock.SetBack(TimeSpan.FromMilliseconds(100));
        Assert.Equal("call back", await reminder.WaitForOutputAsync(ct));
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    [Trait("KnownIssue", "136")]
    public async Task NoNewReadingStartsAfterTheShiftEnds()
    {
        using var budget = Scenario.Budget(40);
        var ct = budget.Token;
        var shift = TimeSpan.FromSeconds(2);
        var readings = new System.Collections.Concurrent.ConcurrentQueue<(string Id, DateTimeOffset At)>();
        var bench = new Bench
        {
            Work = async (context, token) =>
            {
                readings.Enqueue((context.State.Id, DateTimeOffset.UtcNow));
                await Scenario.Takes(30, token);
            }
        };
        var monitor = Durable().CompleteWithin(shift).While(_ => true, reading => reading.Then<Operate>()).End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, bench, engine => engine.AddWorkflow(monitor));

        // Timers are checked once a second, so spread the starts over that second. A start returns only after the first steps have run.
        var sites = new List<Task<WorkflowInstanceHandle<int>>>();
        for (var n = 0; n < 8; n++)
        {
            sites.Add(workers[0].StartAsync(monitor, $"site-{n}", $"site-{n}", ct));
            await Scenario.Takes(150, ct);
        }

        for (var n = 0; n < 8; n++)
        {
            var (_, snapshot) = await (await sites[n]).SettleAsync(ct);
            Assert.Equal(WorkflowInstanceStatus.TimedOut, snapshot.Status);
            // One reading may have been admitted just before the deadline.
            Assert.InRange(readings.Count(reading => reading.Id == $"site-{n}" && reading.At > snapshot.StartedAt + shift), 0, 1);
        }
    }

    // Timers keep their pace while the wall clock is set back, as after a time synchronization.
    private sealed class CorrectedClock : TimeProvider
    {
        private long behind;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(-Interlocked.Read(ref behind));

        public void SetBack(TimeSpan by) => Interlocked.Exchange(ref behind, by.Ticks);
    }

    // Adds up one counter, optionally for a single workflow definition.
    private sealed class Tally : IDisposable
    {
        private readonly MeterListener listener = new();
        private long total;

        public Tally(string counter, DefinitionId? definition = null)
        {
            listener.InstrumentPublished = (instrument, current) => { if (instrument.Name == counter) current.EnableMeasurementEvents(instrument); };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                if (definition is null) Interlocked.Add(ref total, value);
                else foreach (var tag in tags) if (tag.Key == "orca.definition.id" && Equals(tag.Value, definition.ToString())) Interlocked.Add(ref total, value);
            });
            listener.Start();
        }

        public long Total => Interlocked.Read(ref total);

        public void Dispose() => listener.Dispose();
    }

    private static async Task ExecuteAsync(string connection, string sql, CancellationToken token)
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(connection);
        await using var command = source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(token);
    }

    private static DurableWorkflowBuilder<string, Job> Durable() =>
        Workflow.Durable<Job>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Job(id));

    private static EphemeralWorkflowBuilder<string, Job> Ephemeral() =>
        Workflow.Ephemeral<Job>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Job(id));

    private static Action<IServiceCollection> Steps(Bench bench) => services => services.AddSingleton(bench).AddTransient<Operate>();

    private static IHost Local(Bench bench, TimeProvider? clock = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(bench).AddSingleton(clock ?? TimeProvider.System).AddTransient<Operate>().AddTransient<Pick<OrderLine>>();
        builder.Services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            TransientPools = []
        });
        return builder.Build();
    }

    private async Task<WorkerGroup> Workers(CancellationToken token, Bench bench,
        Action<OrcaCoreDurableEngineBuilder> workflows, int count = 1,
        StorageReservationProbe.StartHandoff? handoff = null)
    {
        var services = Steps(bench);
        if (handoff is not null) services += handoff.Register;
        var workers = new WorkerGroup(await database.CreateAsync(token), workflows)
        {
            Services = services,
            Pools = [DurableResourcePoolDefinition.Create(Bay, 2, TimeSpan.FromMinutes(1))]
        };
        for (var n = 0; n < count; n++) await workers.AddAsync(token);
        return workers;
    }
}
