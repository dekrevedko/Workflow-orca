using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

// A release pipeline as a DAG: flaky checks, failed suites, late approvals and cancellation.
[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class DagJourneyExamples(ScenarioDatabase database) : IClassFixture<ScenarioDatabase>
{
    private static readonly WorkflowEventContract<string> Approved =
        WorkflowEventContract<string>.Create(EventName.Create("release-approved"), EventContractVersion.Initial);

    public sealed record Release(string Version, int Size);
    public sealed record NodeInput(string Name, int Size);
    public sealed record Finished(string Name, int Size);
    public sealed record Work(string Name, int Size);

    public sealed class Log
    {
        public ConcurrentQueue<string> Entered { get; } = new();
    }

    public sealed class RunTask(Log log) : IStep<Work>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Work> context, CancellationToken token)
        {
            log.Entered.Enqueue(context.State.Name);
            if (context.State.Name == "broken suite") throw new IOException("Tests failed.");
            if (context.State.Name == "flaky suite" && context.Execution.AttemptNumber < 3) throw new IOException("Agent lost.");
            context.ReplaceState(context.State with { Size = context.State.Size + 1 });
            return new(new StepResult.Completed());
        }
    }

    [Fact]
    public async Task ReleaseShipsAfterAFlakySuiteRecovers()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var log = new Log();
        var task = Runs();
        var graph = Pipeline();
        var build = graph.Node(Id("build"), task.Reference).MapInput(c => new NodeInput("build", c.RunInput.Size));
        var unit = graph.Node(Id("unit"), task.Reference).DependsOn(build).MapInput(c => new NodeInput("unit suite", c.OutputOf(build).Size));
        var browser = graph.Node(Id("browser"), task.Reference).DependsOn(build).MapInput(c => new NodeInput("flaky suite", c.OutputOf(build).Size));
        var ship = graph.Node(Id("ship"), task.Reference).DependsOn(unit, browser)
            .MapInput(c => new NodeInput("ship", c.OutputOf(unit).Size + c.OutputOf(browser).Size));
        await using var workers = await Workers(ct, log, task);

        var run = await StartAsync(workers, graph.Build(), ct);
        Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(ct)).Status);
        Assert.Equal(new Finished("ship", 25), Assert.IsType<DagNodeOutputResult<Finished>.Available>(await run.GetOutputAsync(ship, ct)).Output);
    }

    [Fact]
    public async Task BrokenSuiteBlocksOnlyTheTasksThatNeedIt()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var log = new Log();
        var task = Runs();
        var graph = Pipeline();
        var build = graph.Node(Id("build"), task.Reference).MapInput(_ => new NodeInput("build", 1));
        var suite = graph.Node(Id("suite"), task.Reference).DependsOn(build).MapInput(_ => new NodeInput("broken suite", 1));
        var docs = graph.Node(Id("docs"), task.Reference).DependsOn(build).MapInput(_ => new NodeInput("docs", 1));
        graph.Node(Id("publish-docs"), task.Reference).DependsOn(docs).MapInput(_ => new NodeInput("publish docs", 1));
        graph.Node(Id("ship"), task.Reference).DependsOn(suite, docs).MapInput(_ => new NodeInput("ship", 1));
        await using var workers = await Workers(ct, log, task);

        var run = await (await StartAsync(workers, graph.Build(), ct)).WaitForTerminalAsync(ct);
        Assert.Equal(DagRunStatus.Failed, run.Status);
        Assert.Equal("build Succeeded, suite Failed CHILD_FAILED, docs Succeeded, publish-docs Succeeded, ship DependencyBlocked DEPENDENCY_BLOCKED", Describe(run));
        Assert.DoesNotContain("ship", log.Entered);
    }

    [Fact]
    public async Task InvalidMappingFailsItsNodeWithoutStartingIt()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var log = new Log();
        var task = Runs();
        var graph = Pipeline();
        var build = graph.Node(Id("build"), task.Reference).MapInput(_ => new NodeInput("build", 1));
        var sign = graph.Node(Id("sign"), task.Reference).DependsOn(build)
            .MapInput(c => c.OutputOf(build).Size > 100 ? new NodeInput("sign", 1) : throw new InvalidOperationException("No certificate for this build."));
        graph.Node(Id("ship"), task.Reference).DependsOn(sign).MapInput(_ => new NodeInput("ship", 1));
        await using var workers = await Workers(ct, log, task);

        var run = await (await StartAsync(workers, graph.Build(), ct)).WaitForTerminalAsync(ct);
        Assert.Equal("build Succeeded, sign Failed DAG_INPUT_MAPPING_INVALID, ship DependencyBlocked DEPENDENCY_BLOCKED", Describe(run));
        Assert.Equal(["build"], log.Entered.Distinct());
    }

    [Fact]
    public async Task ReleaseStopsWhenNobodyApprovesInTime()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var log = new Log();
        var (task, approval) = (Runs(), Approval(TimeSpan.FromSeconds(2)));
        var graph = Pipeline();
        var gate = graph.Node(Id("approval"), approval.Reference).MapInput(c => new NodeInput(c.RunInput.Version, 1));
        graph.Node(Id("ship"), task.Reference).DependsOn(gate).MapInput(_ => new NodeInput("ship", 1));
        await using var workers = await Workers(ct, log, task, approval);

        var run = await (await StartAsync(workers, graph.Build(), ct)).WaitForTerminalAsync(ct);
        Assert.Equal("approval Failed CHILD_FAILED, ship DependencyBlocked DEPENDENCY_BLOCKED", Describe(run));
        Assert.Empty(log.Entered);
    }

    [Fact]
    public async Task CancelledReleaseAlsoCancelsItsPendingApproval()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var log = new Log();
        var (task, approval) = (Runs(), Approval(TimeSpan.FromHours(1)));
        var graph = Pipeline();
        var gate = graph.Node(Id("approval"), approval.Reference).MapInput(c => new NodeInput(c.RunInput.Version, 1));
        graph.Node(Id("ship"), task.Reference).DependsOn(gate).MapInput(_ => new NodeInput("ship", 1));
        await using var workers = await Workers(ct, log, task, approval);

        var run = await StartAsync(workers, graph.Build(), ct);
        var child = await PendingApprovalAsync(run, workers[1], approval, ct);
        Assert.Equal(DagCancellationRequestStatus.Requested, await run.RequestCancellationAsync(ct));

        Assert.Equal(DagRunStatus.Cancelled, (await run.WaitForTerminalAsync(ct)).Status);
        var request = await workers[1].Registry().GetRequiredHandle(approval.Reference).GetInstanceAsync(child, ct);
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await request.GetSnapshotAsync(ct)).Status);
        Assert.Empty(log.Entered);
    }

    [Fact]
    public async Task ApprovalReceivedByAnotherWorkerReleasesTheNextNode()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var log = new Log();
        var (task, approval) = (Runs(), Approval(TimeSpan.FromMinutes(1)));
        var graph = Pipeline();
        var gate = graph.Node(Id("approval"), approval.Reference).MapInput(c => new NodeInput(c.RunInput.Version, 4));
        var ship = graph.Node(Id("ship"), task.Reference).DependsOn(gate).MapInput(c => new NodeInput("ship", c.OutputOf(gate).Size));
        await using var workers = await Workers(ct, log, task, approval);

        var run = await StartAsync(workers, graph.Build(), ct);
        var child = await PendingApprovalAsync(run, workers[1], approval, ct);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
            await workers[1].SendAsync(Approved, "approval-1", "v42", new WorkflowEventRoute.Direct(child), "ok", ct));

        Assert.Equal(DagRunStatus.Succeeded, (await run.WaitForTerminalAsync(ct)).Status);
        Assert.Equal(new Finished("ship", 5), Assert.IsType<DagNodeOutputResult<Finished>.Available>(await run.GetOutputAsync(ship, ct)).Output);
    }

    private static DagNodeId Id(string value) => DagNodeId.Create(value);

    private static WorkflowDagBuilder<Release> Pipeline() => OrcaCore.Dag.Dag.Define<Release>(DefinitionId.New(), DefinitionVersion.Initial);

    private static DurableWorkflowDefinition<NodeInput, Finished> Runs() =>
        Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial).Init<NodeInput>(input => new Work(input.Name, input.Size))
            .Then<RunTask>().WithRetry(3, TimeSpan.FromMilliseconds(100)).End(s => new Finished(s.Value.Name, s.Value.Size)).Build();

    private static DurableWorkflowDefinition<NodeInput, Finished> Approval(TimeSpan limit) =>
        Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial).Init<NodeInput>(input => new Work(input.Name, input.Size))
            .Wait(Approved, s => CorrelationId.Create(s.Value.Name), limit).End(s => new Finished(s.Value.Name, s.Value.Size)).Build();

    private static string Describe(DagRunSnapshot run) => string.Join(", ", run.Nodes.Select(node =>
        $"{node.NodeId.Value} {node.Status}{(node.Failure is { } failure ? $" {failure.Code}" : "")}"));

    // A running node reports its child ID as soon as the start is authorized, which can be before the child exists.
    private static async Task<InstanceId> PendingApprovalAsync(DagRunHandle run, IHost worker,
        DurableWorkflowDefinition<NodeInput, Finished> approval, CancellationToken token)
    {
        InstanceId? child = null;
        await Scenario.Eventually(async () =>
        {
            child = (await run.GetSnapshotAsync(token)).Nodes[0].ChildInstanceId;
            if (child is null) return false;
            try
            {
                var request = await worker.Registry().GetRequiredHandle(approval.Reference).GetInstanceAsync(child, token);
                return (await request.GetSnapshotAsync(token)).ActiveWaits.Count == 1;
            }
            catch (WorkflowInstanceNotFoundException) { return false; }
        }, token);
        return child!;
    }

    private static async Task<DagRunHandle> StartAsync(WorkerGroup workers, WorkflowDagPlan<Release> plan, CancellationToken token)
    {
        // Every worker registers the plan, so any of them can progress the run.
        workers[1].Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var definition = workers[0].Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        return (await definition.StartOrGetAsync(new Release("v42", 10), StartIdempotencyKey.Create("v42"), token)).GetHandleOrThrow();
    }

    private async Task<WorkerGroup> Workers(CancellationToken token, Log log, params DurableWorkflowDefinition<NodeInput, Finished>[] tasks)
    {
        var workers = new WorkerGroup(await database.CreateAsync(token), engine => { foreach (var task in tasks) engine.AddWorkflow(task); })
        {
            Services = services => services.AddSingleton(log).AddTransient<RunTask>(),
            AfterEngine = services => services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 })
        };
        for (var n = 0; n < 2; n++) await workers.AddAsync(token);
        return workers;
    }
}
