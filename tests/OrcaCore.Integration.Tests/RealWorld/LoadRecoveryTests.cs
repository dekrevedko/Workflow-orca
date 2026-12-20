using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

// Batches that keep running while workers leave, resources run out and deadlines expire.
[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class LoadRecoveryTests(ScenarioDatabase database) : IClassFixture<ScenarioDatabase>
{
    private static readonly WorkflowEventContract<string> Documents =
        WorkflowEventContract<string>.Create(EventName.Create("documents-received"), EventContractVersion.Initial);
    private static readonly WorkflowEventContract<string> Decision =
        WorkflowEventContract<string>.Create(EventName.Create("loan-decided"), EventContractVersion.Initial);
    private static readonly ResourcePoolName Crane = ResourcePoolName.Create("crane");

    public sealed record Job(string Id, int Line = 0, int Done = 0, string Notes = "");

    // Shared by every worker in a scenario, so it sees work done anywhere.
    public sealed class Site
    {
        private int busy;
        private int peak;

        public ConcurrentDictionary<(string Operation, int Attempt), string> Attempts { get; } = new();
        public ConcurrentDictionary<string, string> Published { get; } = new();
        public ConcurrentQueue<DateTimeOffset> Entries { get; } = new();
        public int Peak => Volatile.Read(ref peak);

        public IDisposable Occupy()
        {
            var now = Interlocked.Increment(ref busy);
            int seen;
            while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
            return new Release(() => Interlocked.Decrement(ref busy));
        }

        private sealed class Release(Action release) : IDisposable
        {
            public void Dispose() => release();
        }
    }

    // The first attempt of every visit fails, so a correct result always depends on a retry.
    public sealed class PostInvoice(Site site) : IStep<Job>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Job> context, CancellationToken token)
        {
            site.Attempts[(context.Execution.OperationId.Value, context.Execution.AttemptNumber)] = $"{context.State.Id}/{context.State.Line}/{context.State.Done}";
            await Scenario.Takes(20, token);
            if (context.Execution.AttemptNumber == 1) throw new IOException("Ledger is busy.");
            context.ReplaceState(context.State with { Done = context.State.Done + 1 });
            return new StepResult.Completed();
        }
    }

    public sealed class LiftContainer(Site site) : IStep<Job>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Job> context, CancellationToken token)
        {
            using (site.Occupy()) await Scenario.Takes(60, token);
            context.ReplaceState(context.State with { Done = context.State.Done + 1 });
            return new StepResult.Completed();
        }
    }

    public sealed class ReadSensor(Site site) : IStep<Job>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Job> context, CancellationToken token)
        {
            site.Entries.Enqueue(DateTimeOffset.UtcNow);
            await Scenario.Takes(50, token);
            return new StepResult.Completed();
        }
    }

    public sealed class FileDocuments : IStep<Job>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Job> context, CancellationToken token)
        {
            context.ReplaceState(context.State with { Notes = $"{context.State.Notes}{context.ResumedEvent?.GetPayload(Documents) ?? "missing"} " });
            return new(new StepResult.Completed());
        }
    }

    public sealed class ReviewByHand : IStep<Job>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Job> context, CancellationToken token)
        {
            context.ReplaceState(context.State with { Notes = $"{context.State.Notes}reviewed " });
            return new(new StepResult.Completed());
        }
    }

    // Claims held by a worker that vanished stay reserved for up to five minutes, so this run can take that long.
    // ContractRegressionTests covers the graceful case (issue #115).
    [Fact(Explicit = true)]
    public async Task InvoiceBatchesFinishAfterAWorkerVanishesMidRun()
    {
        using var budget = Scenario.Budget(480);
        var ct = budget.Token;
        var site = new Site();
        var batch = Begin().ForEach<int, Job, int>(_ => Enumerable.Range(0, 24).ToArray(), ForEachOptions.Create(24, 4),
                line => new Job("line", line.Item), line => line.Then<PostInvoice>().WithRetry(3, TimeSpan.FromMilliseconds(100)).Return(s => s.Value.Line))
            .WhenAll((s, lines) => s.Value with { Done = lines.Sum(line => line.Result) })
            .End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, site, engine => engine.AddWorkflow(batch), count: 2);

        var leaving = workers[0];
        // The start call can fail with its worker. The key is all a caller needs to find the batch again.
        var starts = Enumerable.Range(0, 6).Select(n => workers[n].StartAsync(batch, $"batch-{n}", $"batch-{n}", ct)).ToArray();
        await Scenario.Eventually(() => Task.FromResult(site.Attempts.Count > 20), ct);
        workers.Abandon(leaving);
        await workers.AddAsync(ct);
        await Task.WhenAll(starts.Select(start => start.ContinueWith(_ => { }, CancellationToken.None)));

        for (var n = 0; n < 6; n++)
        {
            var reopened = await ReopenAsync(workers, batch, $"batch-{n}", ct);
            Assert.Equal(276, await reopened.WaitForOutputAsync(ct));
        }
        Assert.Equal(144, site.Attempts.Keys.Select(attempt => attempt.Operation).Distinct().Count());
    }

    [Fact]
    public async Task EveryVisitToAStepHasItsOwnOperationAndRetryBudget()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var site = new Site();
        var retry = TimeSpan.FromMilliseconds(20);
        var close = Begin()
            .While(s => s.Value.Done < 6, week => week.Then<PostInvoice>().WithRetry(2, retry).Then<PostInvoice>().WithRetry(2, retry))
            .ForEach<int, Job, int>(_ => Enumerable.Range(0, 6).ToArray(), ForEachOptions.Create(6, 3), line => new Job("sales", line.Item),
                line => line.Then<PostInvoice>().WithRetry(2, retry).Return(s => s.Value.Done)).WhenAll((s, _) => s.Value)
            .ForEach<int, Job, int>(_ => Enumerable.Range(0, 6).ToArray(), ForEachOptions.Create(6, 3), line => new Job("refunds", line.Item),
                line => line.Then<PostInvoice>().WithRetry(2, retry).Return(s => s.Value.Done)).WhenAll((s, _) => s.Value)
            .End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, site, engine => engine.AddWorkflow(close), count: 1);

        var month = await workers[0].StartAsync(close, "june", "june", ct);
        Assert.Equal(6, await month.WaitForOutputAsync(ct));

        // Six loop visits and two batches of six. Each visit fails once and succeeds on attempt two.
        var operations = site.Attempts.GroupBy(attempt => attempt.Key.Operation).ToArray();
        Assert.Equal(18, operations.Length);
        Assert.All(operations, operation =>
        {
            Assert.Equal([1, 2], operation.Select(attempt => attempt.Key.Attempt).Order());
            Assert.Single(operation.Select(attempt => attempt.Value).Distinct());
        });
    }

    [Fact]
    public async Task MonitoringStopsAtTheShiftDeadline()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var site = new Site();
        var shift = TimeSpan.FromSeconds(3);
        var monitor = Begin().CompleteWithin(shift).While(_ => true, reading => reading.Then<ReadSensor>()).End(s => s.Value.Id).Build();
        await using var workers = await Workers(ct, site, engine => engine.AddWorkflow(monitor), count: 2);

        var (_, snapshot) = await (await workers[0].StartAsync(monitor, "boiler", "boiler", ct)).SettleAsync(ct);

        Assert.Equal(WorkflowInstanceStatus.TimedOut, snapshot.Status);
        Assert.Equal("WF-DEADLINE-EXCEEDED", snapshot.Failure?.Code);
        Assert.NotEmpty(site.Entries);
        // Each worker may still enter one step it had already admitted. The loop must not go on.
        // ContractRegressionTests covers steps that start after the deadline but before the workflow ends (issue #136).
        var readings = site.Entries.Count;
        await Scenario.Takes(1000, ct);
        Assert.InRange(site.Entries.Count - readings, 0, 2);
    }

    // With two or more workers, jobs can get stuck. ContractRegressionTests covers that case (issue #77).
    [Fact]
    public async Task CraneCapacityHoldsForAQueueOfLifts()
    {
        using var budget = Scenario.Budget(120);
        var ct = budget.Token;
        var site = new Site();
        var lift = Begin().AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Crane, 1)), work => work.Then<LiftContainer>())
            .End(s => s.Value.Done).Build();
        await using var workers = await Workers(ct, site, engine => engine.AddWorkflow(lift), count: 1,
            [DurableResourcePoolDefinition.Create(Crane, 2, TimeSpan.FromMinutes(1))]);

        var lifts = await Task.WhenAll(Enumerable.Range(0, 24).Select(n => workers[n].StartAsync(lift, $"box-{n}", $"box-{n}", ct)));
        foreach (var box in lifts) Assert.Equal(1, await box.WaitForOutputAsync(ct));
        Assert.InRange(site.Peak, 1, 2);
    }

    [Fact]
    public async Task LoanApplicationsCombineMostBlocksWhileAWorkerIsReplaced()
    {
        using var budget = Scenario.Budget(150);
        var ct = budget.Token;
        var site = new Site();
        var application = Begin().CompleteWithin(TimeSpan.FromMinutes(5))
            .Then<PostInvoice>().WithRetry(3, TimeSpan.FromMilliseconds(100)).WithStepTimeout(TimeSpan.FromSeconds(20))
            .If(s => s.Value.Id.EndsWith('0'), large => large.Then<ReviewByHand>())
            .Wait(Documents, s => CorrelationId.Create(s.Value.Id), TimeSpan.FromMinutes(2)).Then<FileDocuments>()
            .Delay(TimeSpan.FromMilliseconds(300))
            .Then<LiftContainer>()
            .ForEach<int, Job, int>(_ => [1, 2, 3], ForEachOptions.Create(3, 2), guarantor => new Job("guarantor", guarantor.Item),
                guarantor => guarantor.Then<PostInvoice>().WithRetry(2).Return(s => s.Value.Line))
            .WhenAllOutcomes((s, checks) => s.Value with { Line = checks.OfType<ForEachItemOutcome<int>.Succeeded>().Sum(check => check.Result) })
            .Publish(Decision, s => CorrelationId.Create(s.Value.Id), s => $"{s.Value.Notes}{s.Value.Line}")
            .End(s => $"{s.Value.Notes}{s.Value.Line} {s.Value.Done}").Build();
        await using var workers = await Workers(ct, site, engine => engine.AddWorkflow(application), count: 3);

        var loans = await Task.WhenAll(Enumerable.Range(0, 20).Select(n => workers[n].StartAsync(application, $"loan-{n}", $"loan-{n}", ct)));
        foreach (var loan in loans)
            await Scenario.Eventually(async () => (await loan.GetSnapshotAsync(ct)).ActiveWaits.Count == 1, ct);
        await workers.StopAsync(workers[0]);
        await workers.AddAsync(ct);

        for (var n = 0; n < loans.Length; n++)
        {
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await workers[n].SendAsync(Documents, $"documents-{n}", $"loan-{n}",
                new WorkflowEventRoute.Correlation(application.DefinitionId), $"file-{n}", ct));
        }

        for (var n = 0; n < loans.Length; n++)
        {
            var loan = await workers[n].Registry().GetRequiredHandle(application.Reference).GetInstanceAsync(loans[n].InstanceId, ct);
            var review = n % 10 == 0 ? "reviewed " : "";
            Assert.Equal($"{review}file-{n} 6 2", await loan.WaitForOutputAsync(ct));
        }
        await Scenario.Eventually(() => Task.FromResult(site.Published.Count == loans.Length), ct);
        Assert.All(site.Published, decision => Assert.EndsWith($"{decision.Key.Replace("loan", "file")} 6", decision.Value));
    }

    private sealed class Mailbox(Site site) : IWorkflowEventDispatcher
    {
        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
        {
            site.Published[message.CorrelationId.Value] = message.GetPayload(Decision);
            return new(new WorkflowEventDispatchResult.Succeeded());
        }
    }

    private static DurableWorkflowBuilder<string, Job> Begin() =>
        Workflow.Durable<Job>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Job(id));

    // A replayed start can report "already running" while another caller drives the batch (issue #88).
    private static async Task<WorkflowInstanceHandle<TOutput>> ReopenAsync<TOutput>(WorkerGroup workers,
        DurableWorkflowDefinition<string, TOutput> definition, string key, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await workers[attempt].StartAsync(definition, key, key, token); }
            catch (InvalidOperationException error) when (error.Message.Contains("already has a running", StringComparison.Ordinal))
            {
                await Scenario.Takes(100, token);
            }
        }
    }

    private async Task<WorkerGroup> Workers(CancellationToken token, Site site, Action<OrcaCoreDurableEngineBuilder> workflows, int count,
        IReadOnlyList<DurableResourcePoolDefinition>? pools = null)
    {
        var workers = new WorkerGroup(await database.CreateAsync(token), workflows)
        {
            Pools = pools ?? [],
            Services = services => services.AddSingleton(site).AddOrcaCoreEventWriter(Decision)
                .AddSingleton<IWorkflowEventDispatcher, Mailbox>()
                .AddTransient<PostInvoice>().AddTransient<LiftContainer>().AddTransient<ReadSensor>()
                .AddTransient<FileDocuments>().AddTransient<ReviewByHand>()
        };
        for (var n = 0; n < count; n++) await workers.AddAsync(token);
        return workers;
    }
}
