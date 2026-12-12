using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using static Evidence;

internal sealed class Worker
{
    private static readonly DefinitionId WorkflowId = DefinitionId.Parse("af48300c-fd4b-4d46-8ac6-58c481795001");
    private static readonly DefinitionId DagId = DefinitionId.Parse("af48300c-fd4b-4d46-8ac6-58c481795002");
    private static readonly StartIdempotencyKey WorkflowKey = StartIdempotencyKey.Create("p06-workflow");
    private static readonly StartIdempotencyKey DagKey = StartIdempotencyKey.Create("p06-dag");
    private static int initCalls, stepCalls, outputCalls, mapCalls;

    internal static async Task RunAsync(string[] args, CancellationToken token)
    {
        VerifyLoadedPackages();
        var connection = Env("ORCA_P06_CONNECTION");
        var schema = Env("ORCA_P06_SCHEMA");
        switch (args)
        {
            case ["connect", var expected]:
                await CheckConnectionAsync(connection, expected, token);
                return;
            case ["hold"]:
                await HoldAsync(connection, schema, token);
                return;
        }

        var changed = args[0] == "reject-binding";
        var definition = Definition(changed);
        var registrations = new ServiceCollection();
        registrations.AddTransient<Increment>();
        registrations.AddSingleton<IMessageDispatcher, LifecycleAcknowledgement>();
        registrations.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
        var engine = registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("p06"), Pools = [] }
        }).AddWorkflow(definition);
        if (args[0] == "reject-catalog") engine.AddWorkflow(Definition(true));
        registrations.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });
        await using var root = registrations.BuildServiceProvider();

        if (args[0] == "reject-catalog")
        {
            try
            {
                _ = root.GetRequiredService<IWorkflowDefinitionRegistry>();
                throw new InvalidOperationException("P06.Catalog: registry accepted a conflicting staged definition.");
            }
            catch (WorkflowDefinitionRegistrationConflictException error)
            {
                Require(error.Conflict.DefinitionId.Equals(WorkflowId), "Catalog conflict identified a different workflow.");
                Require(!error.Conflict.ExistingFingerprint.Equals(error.Conflict.AttemptedFingerprint),
                    "Catalog conflict did not carry distinct fingerprints.");
                Write("catalog-rejected", new { error.Code, error.Conflict });
            }
            RequireNoAuthorCalls();
            return;
        }

        var workflow = root.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var graph = OrcaCore.Dag.Dag.Define<int>(DagId, DefinitionVersion.Initial);
        var first = graph.Node(DagNodeId.Create("first"), definition.Reference)
            .MapInput(input => Map(input.RunInput));
        var last = graph.Node(DagNodeId.Create(changed ? "changed" : "last"), definition.Reference)
            .DependsOn(first).MapInput(input => Map(input.OutputOf(first)));
        var dag = root.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
        var services = root.GetServices<IHostedService>().ToArray();
        var initializer = services.Single(service => service.GetType().Assembly == typeof(PostgreSqlDurableProviderOptions).Assembly);
        switch (args)
        {
            case ["preflight"]:
                await RunServicesAsync([initializer], () => Task.CompletedTask, token);
                RequireNoAuthorCalls();
                Write("preflight-ready", new { workflow.DefinitionFingerprint, Dag = dag.DefinitionFingerprint });
                break;
            case ["reject-migration"]:
                try
                {
                    await RunServicesAsync([initializer], () => Task.CompletedTask, token);
                    throw new InvalidOperationException("P06.Migration: initializer accepted the changed applied digest.");
                }
                catch (InvalidOperationException error) when (error.Message ==
                    "Applied migration '001_initial' content has changed; reset the unreleased provider database or add a new migration id.")
                {
                    Write("migration-rejected", new { error.Message });
                }
                RequireNoAuthorCalls();
                break;
            case ["admit"]:
                await RunServicesAsync(services, async () =>
                {
                    var start = await workflow.StartOrGetAsync(17, WorkflowKey, token);
                    Require(start is WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted { WasExisting: false },
                        "Expected one fresh workflow.");
                    var launched = await dag.StartOrGetAsync(29, DagKey, token);
                    Require(launched is DagStartResult.Accepted { WasExisting: false }, "Expected one fresh DAG.");
                    var instance = start.GetHandleOrThrow();
                    var run = launched.GetHandleOrThrow();
                    var output = await instance.WaitForOutputAsync(token);
                    var terminal = await run.WaitForTerminalAsync(token);
                    Require(terminal.Status == DagRunStatus.Succeeded, "DAG did not succeed.");
                    var receipt = await ObserveAsync(workflow, dag, instance, run, last, token);
                    Require(output == receipt.WorkflowOutput, "Workflow wait and terminal output disagree.");
                    await Native.DrainAsync(connection, schema, token);
                    Require((initCalls, stepCalls, outputCalls, mapCalls) == (3, 3, 3, 2),
                        "Actual author callbacks do not match one workflow and two child admissions.");
                    Write("author-calls", new { initCalls, stepCalls, outputCalls, mapCalls });
                    Write("admitted", receipt);
                }, token);
                break;
            case ["observe", var instanceId, var runId]:
                var replay = await workflow.StartOrGetAsync(17, WorkflowKey, token);
                Require(replay is WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted { WasExisting: true } existing &&
                        existing.Handle.InstanceId.Equals(InstanceId.Parse(instanceId)), "Compatible start key did not reopen the original workflow.");
                var observed = await ObserveAsync(workflow, dag, replay.GetHandleOrThrow(),
                    await dag.GetRunAsync(DagRunId.Parse(runId), token), last, token);
                RequireNoAuthorCalls();
                Write("observed", observed);
                break;
            case ["reject-binding", var dagId, var oldWorkflowFingerprint, var oldDagFingerprint]:
                await RejectBindingAsync(workflow, dag, dagId, oldWorkflowFingerprint, oldDagFingerprint, token);
                RequireNoAuthorCalls();
                break;
            case ["reject-preview-projection", var previewInstance, var previewDag]:
                await RejectMissingPriorIdentitiesAsync(workflow, dag, previewInstance, previewDag, token);
                RequireNoAuthorCalls();
                break;
            default:
                throw new ArgumentException("Unknown P06 worker command.");
        }
    }

    private static DurableWorkflowDefinition<int, int> Definition(bool changed)
    {
        var plan = Workflow.Durable<int>(WorkflowId, DefinitionVersion.Initial).Init<int>(value =>
        {
            Interlocked.Increment(ref initCalls);
            return value;
        });
        if (changed) plan.Delay(TimeSpan.FromSeconds(1));
        return plan.Then<Increment>().End(state =>
        {
            Interlocked.Increment(ref outputCalls);
            return state.Value;
        }).Build();
    }

    private sealed class LifecycleAcknowledgement : IMessageDispatcher
    {
        public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
            Task.FromResult(record.Kind == "workflow-lifecycle-v1" ? DispatchResult.Success : DispatchResult.PermanentFailure);
    }

    private sealed class Increment : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref stepCalls);
            context.ReplaceState(context.State + 1);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static int Map(int value)
    {
        Interlocked.Increment(ref mapCalls);
        return value;
    }

    private static async Task<RunReceipt> ObserveAsync(DurableDefinitionHandle<int, int> workflow, DagDefinitionHandle<int> dag,
        WorkflowInstanceHandle<int> instance, DagRunHandle run, DagNodeRef<int> last, CancellationToken token)
    {
        var snapshot = await instance.GetSnapshotAsync(token);
        var runSnapshot = await run.GetSnapshotAsync(token);
        var output = await instance.GetOutputAsync(token);
        var dagOutput = await run.GetOutputAsync(last, token);
        Require(snapshot.Status == WorkflowInstanceStatus.Completed && runSnapshot.Status == DagRunStatus.Succeeded,
            "The stored workflow or DAG was not terminal and successful.");
        Require(output is WorkflowOutputResult<int>.Available { Output: 18 } &&
                dagOutput is DagNodeOutputResult<int>.Available { Output: 31 }, "The stored outputs differ.");
        Require(snapshot.DefinitionFingerprint.Equals(workflow.DefinitionFingerprint) &&
                runSnapshot.DefinitionFingerprint.Equals(dag.DefinitionFingerprint), "Stored definition fingerprints differ.");
        var children = runSnapshot.Nodes.Select(node => node.ChildInstanceId?.ToString()
            ?? throw new InvalidOperationException("A DAG child was never admitted.")).ToArray();
        Require(children.Length == 2 && children.Distinct().Count() == 2, "Expected two distinct stored child identities.");
        return new RunReceipt(instance.InstanceId.ToString(), run.RunId.ToString(), children,
            workflow.DefinitionFingerprint.Value, dag.DefinitionFingerprint.Value, 18, 31);
    }

    private static async Task RejectBindingAsync(DurableDefinitionHandle<int, int> workflow, DagDefinitionHandle<int> dag,
        string dagId, string originalWorkflow, string originalDag, CancellationToken token)
    {
        try
        {
            _ = (await workflow.StartOrGetAsync(17, WorkflowKey, token)).GetHandleOrThrow();
            throw new InvalidOperationException("P06.WorkflowBinding: mismatched definition accepted the committed key.");
        }
        catch (WorkflowStartIdempotencyConflictException error)
        {
            var conflict = error.Conflict;
            Require(conflict.Key.Equals(WorkflowKey) && conflict.ExistingDefinitionId.Equals(workflow.DefinitionId) &&
                    conflict.ExistingDefinitionVersion.Equals(workflow.DefinitionVersion) &&
                    conflict.AttemptedDefinitionId.Equals(workflow.DefinitionId) &&
                    conflict.AttemptedDefinitionVersion.Equals(workflow.DefinitionVersion) &&
                    conflict.ExistingDefinitionFingerprint.Value == originalWorkflow &&
                    conflict.AttemptedDefinitionFingerprint.Equals(workflow.DefinitionFingerprint) &&
                    originalWorkflow != workflow.DefinitionFingerprint.Value &&
                    conflict.ExistingInputFingerprint.Equals(conflict.AttemptedInputFingerprint),
                "Workflow conflict did not isolate the persisted structural binding.");
            Write("workflow-binding-rejected", new { error.Code, conflict });
        }

        try
        {
            _ = await dag.GetRunAsync(DagRunId.Parse(dagId), token);
            throw new InvalidOperationException("P06.DagBinding: mismatched definition reopened the prior run.");
        }
        catch (DagRunDefinitionMismatchException error)
        {
            Require(error.RunId.Equals(DagRunId.Parse(dagId)) &&
                    error.ExpectedDefinitionId.Equals(DagId) && error.ExpectedDefinitionId.Equals(error.ActualDefinitionId) &&
                    error.ExpectedDefinitionVersion.Equals(DefinitionVersion.Initial) &&
                    error.ExpectedDefinitionVersion.Equals(error.ActualDefinitionVersion) &&
                    error.ActualDefinitionFingerprint.Value == originalDag &&
                    error.ExpectedDefinitionFingerprint.Equals(dag.DefinitionFingerprint) &&
                    originalDag != dag.DefinitionFingerprint.Value, "DAG conflict did not identify the persisted definition.");
            Write("dag-binding-rejected", new { error.Code, run = dagId, error.ActualDefinitionFingerprint,
                error.ExpectedDefinitionFingerprint });
        }
    }

    private static async Task RejectMissingPriorIdentitiesAsync(DurableDefinitionHandle<int, int> workflow,
        DagDefinitionHandle<int> dag, string workflowId, string dagId, CancellationToken token)
    {
        try
        {
            _ = await workflow.GetInstanceAsync(InstanceId.Parse(workflowId), token);
            throw new InvalidOperationException("Preview workflow was present in the fresh candidate store.");
        }
        catch (WorkflowInstanceNotFoundException error)
        {
            Require(error.InstanceId.Equals(InstanceId.Parse(workflowId)), "Wrong missing workflow.");
            Write("preview-workflow-absent", new { error.Code, error.InstanceId });
        }

        try
        {
            _ = await dag.GetRunAsync(DagRunId.Parse(dagId), token);
            throw new InvalidOperationException("Preview DAG was present in the fresh candidate store.");
        }
        catch (DagRunNotFoundException error)
        {
            Write("preview-dag-absent", new { error.Code, dagId });
        }
    }

    private static async Task CheckConnectionAsync(string connection, string expected, CancellationToken token)
    {
        Require(expected is "allowed" or "42501" or "28000", "Unexpected connection control.");
        await using var session = new NpgsqlConnection(connection);
        try
        {
            await session.OpenAsync(token);
            Require(expected == "allowed", $"P06.Connect: session unexpectedly authenticated during {expected} control.");
            Write("connection-allowed", new { session.ProcessID });
        }
        catch (PostgresException error) when (error.SqlState == expected)
        {
            Write("connection-rejected", new { error.SqlState });
        }
    }

    private static async Task HoldAsync(string connection, string schema, CancellationToken token)
    {
        Require(schema == "p06_preview", "The fenced transaction belongs to preview.");
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await using (var write = new NpgsqlCommand("insert into p06_preview.p06_fence_marker values (17)", session, transaction))
            Require(await write.ExecuteNonQueryAsync(token) == 1, "The held transaction did not stage its marker.");
        Write("writer-held", new { session.ProcessID });

        Require(await Console.In.ReadLineAsync(token) == "probe", "Expected a held-writer probe.");
        await using (var query = new NpgsqlCommand("select count(*) from p06_preview.p06_fence_marker", session, transaction))
            Require((long)(await query.ExecuteScalarAsync(token))! == 1, "Existing writer lost the transaction before the fence.");
        Write("writer-still-live", new { session.ProcessID });

        Require(await Console.In.ReadLineAsync(token) == "commit", "Expected a held-writer commit attempt.");
        try
        {
            await transaction.CommitAsync(token);
            throw new InvalidOperationException("P06.StaleWriterCommit: the terminated transaction committed.");
        }
        catch (PostgresException error) when (error.SqlState == "57P01")
        {
            Write("writer-commit-rejected", new { error.SqlState });
        }
        catch (NpgsqlException error) when (error.InnerException is IOException)
        {
            Write("writer-commit-rejected", new { transport = error.InnerException.GetType().Name });
        }
    }

    private static void RequireNoAuthorCalls()
    {
        Require((initCalls, stepCalls, outputCalls, mapCalls) == (0, 0, 0, 0), "P06.AuthorCode: unexpected author calls.");
        Write("no-author-calls", new { initCalls, stepCalls, outputCalls, mapCalls });
    }

    private static async Task RunServicesAsync(IEnumerable<IHostedService> services, Func<Task> body, CancellationToken token)
    {
        var started = new Stack<IHostedService>();
        try
        {
            foreach (var service in services)
            {
                await service.StartAsync(token);
                started.Push(service);
            }
            await body();
        }
        finally
        {
            var errors = new List<Exception>();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            foreach (var service in started)
            {
                try
                {
                    await service.StopAsync(cleanup.Token);
                    if (service is BackgroundService { ExecuteTask: { } running })
                        Require(running.IsCompleted && !running.IsFaulted, $"Hosted service {service.GetType().Name} did not join cleanly.");
                }
                catch (Exception error) { errors.Add(error); }
            }
            if (errors.Count != 0) throw new AggregateException("P06 hosted shutdown failed.", errors);
        }
    }
}
