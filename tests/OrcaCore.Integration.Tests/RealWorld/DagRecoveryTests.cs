using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class DagRecoveryTests : IAsyncLifetime
{
    private readonly JobDatabase database = new();
    private static readonly WorkflowEventContract Approval =
        WorkflowEventContract.Create(EventName.Create("dag-order-approved"), EventContractVersion.Initial);
    private static readonly ResourcePoolName Dock = ResourcePoolName.Create("dag-dock");

    public ValueTask InitializeAsync() => database.InitializeAsync();
    public ValueTask DisposeAsync() => database.DisposeAsync();

    public sealed record Order(string Reference, int Value, int Line = 0);

    public sealed class Ledger(NpgsqlDataSource data)
    {
        public ConcurrentQueue<(string Reference, int Line, string Operation)> Entries { get; } = new();

        public async Task Post(StepContext<Order> context, CancellationToken token)
        {
            var order = context.State;
            var operation = context.Execution.OperationId.Value;
            Entries.Enqueue((order.Reference, order.Line, operation));
            await using var connection = await data.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await using var insert = new NpgsqlCommand(
                "INSERT INTO job_receipt(batch,slice,operation) VALUES ($1,$2,$3) ON CONFLICT DO NOTHING", connection, transaction);
            insert.Parameters.AddWithValue(order.Reference);
            insert.Parameters.AddWithValue(order.Line);
            insert.Parameters.AddWithValue(operation);
            var changed = await insert.ExecuteNonQueryAsync(token);
            if (changed == 0)
            {
                await using var existing = new NpgsqlCommand(
                    "SELECT operation FROM job_receipt WHERE batch=$1 AND slice=$2", connection, transaction);
                existing.Parameters.AddWithValue(order.Reference);
                existing.Parameters.AddWithValue(order.Line);
                Assert.Equal(operation, await existing.ExecuteScalarAsync(token));
            }
            await transaction.CommitAsync(token);
            context.ReplaceState(order with { Value = order.Value + 1 });
        }
    }

    public sealed class PostReceipt(Ledger ledger) : IStep<Order>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Order> context, CancellationToken token)
        {
            await ledger.Post(context, token);
            return new StepResult.Completed();
        }
    }

    private static CancellationTokenSource Budget(int seconds = 75)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        return budget;
    }

    private IHost BuildHost(Action<OrcaCoreDurableEngineBuilder> children, Ledger ledger, int limit = 2, bool dag = true)
    {
        var builder = database.Builder();
        builder.Services.AddSingleton(ledger);
        builder.Services.AddOrcaCoreEventReader(Approval);
        builder.Services.AddTransient<PostReceipt>();
        var catalog = builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("dag-settlement"),
                Pools = [DurableResourcePoolDefinition.Create(Dock, 1, TimeSpan.FromMinutes(10))]
            }
        });
        children(catalog);
        if (dag) builder.Services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = limit });
        return builder.Build();
    }

    private static IDagDefinitionRegistry Registry(IHost host) => host.Services.GetRequiredService<IDagDefinitionRegistry>();

    private static async Task<DagRunSnapshot> Await(DagRunHandle run, Func<DagRunSnapshot, bool> condition, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        DagRunSnapshot? latest = null;
        try
        {
            while (true)
            {
                latest = await run.GetSnapshotAsync(budget.Token);
                if (condition(latest)) return latest;
                await Task.Delay(TimeSpan.FromMilliseconds(35), TimeProvider.System, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Assert.Fail($"DAG state {latest?.Status}; nodes {string.Join(",", latest?.Nodes.Select(node => $"{node.NodeId}:{node.Status}:{node.Failure?.Code}") ?? [])}.");
            throw;
        }
    }

    private static DurableWorkflowDefinition<Order, int> WaitingChild() =>
        Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Order>(value => value)
            .Wait(Approval, s => CorrelationId.Create($"{s.Value.Reference}-{s.Value.Line}"))
            .Then<PostReceipt>().End(s => s.Value.Value).Build();

    private static DurableWorkflowDefinition<Order, int> ImmediateChild() =>
        Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Order>(value => value).Then<PostReceipt>().End(s => s.Value.Value).Build();

    private static async Task Approve(IHost host, DagNodeSnapshot node, Order order, CancellationToken token)
    {
        Assert.NotNull(node.ChildInstanceId);
        var ingress = host.Services.GetRequiredService<IWorkflowEventIngress>();
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(
            WorkflowInboundEvent.Create(Approval, EventId.Create($"approve-{order.Reference}-{order.Line}"),
                CorrelationId.Create($"{order.Reference}-{order.Line}"), null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(node.ChildInstanceId)), token));
    }

    private static async Task WaitForChildWait(IHost host, DurableWorkflowDefinition<Order, int> definition,
        DagNodeSnapshot node, CancellationToken token)
    {
        Assert.NotNull(node.ChildInstanceId);
        var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var registered = registry.GetRequiredHandle(definition.Reference);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        // StartAuthorized is publicly projected as Running before child creation commits.
        // Do not treat that documented admission interval as a missing-child failure.
        while (true)
        {
            try
            {
                var child = await registered.GetInstanceAsync(node.ChildInstanceId, budget.Token);
                if ((await child.GetSnapshotAsync(budget.Token)).ActiveWaits.Count != 0) return;
            }
            catch (WorkflowInstanceNotFoundException) { }
            await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, budget.Token);
        }
    }

    private async Task<long> ReceiptCount(string reference, CancellationToken token)
    {
        await using var count = database.Data.CreateCommand("SELECT count(*) FROM job_receipt WHERE batch=$1");
        count.Parameters.AddWithValue(reference);
        return (long)(await count.ExecuteScalarAsync(token))!;
    }

    [Fact]
    public async Task NullResultfulChildRemainsAnAvailableOutputAndMapsToFallbackAcrossReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var noDiscount = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Order>(order => order).End<string?>(_ => null).Build();
        var post = ImmediateChild();
        var graph = OrcaCore.Dag.Dag.Define<Order>(DefinitionId.New(), DefinitionVersion.Initial);
        var discount = graph.Node(DagNodeId.Create("discount"), noDiscount.Reference).MapInput(c => c.RunInput);
        var settlement = graph.Node(DagNodeId.Create("settlement"), post.Reference).DependsOn(discount)
            .MapInput(c => c.RunInput with { Value = c.OutputOf(discount) is null ? c.RunInput.Value : -1 });
        var plan = graph.Build();
        using var first = BuildHost(c => { c.AddWorkflow(noDiscount); c.AddWorkflow(post); }, ledger);
        await first.StartAsync(ct);
        var run = (await Registry(first).Register(plan).GetHandleOrThrow()
            .StartOrGetAsync(new("no-discount", 850), StartIdempotencyKey.Create("no-discount"), ct)).GetHandleOrThrow();
        var terminal = await run.WaitForTerminalAsync(ct);
        Assert.Equal(DagRunStatus.Succeeded, terminal.Status);
        Assert.True(terminal.Nodes[0].OutputAvailable);
        Assert.Null(Assert.IsType<DagNodeOutputResult<string?>.Available>(await run.GetOutputAsync(discount, ct)).Output);
        await first.StopAsync(ct);
        using var replacement = BuildHost(c => { c.AddWorkflow(noDiscount); c.AddWorkflow(post); }, ledger);
        await replacement.StartAsync(ct);
        var reopened = await Registry(replacement).Register(plan).GetHandleOrThrow().GetRunAsync(run.RunId, ct);
        Assert.Null(Assert.IsType<DagNodeOutputResult<string?>.Available>(await reopened.GetOutputAsync(discount, ct)).Output);
        Assert.Equal(851, Assert.IsType<DagNodeOutputResult<int>.Available>(await reopened.GetOutputAsync(settlement, ct)).Output);
        Assert.Equal(1L, await ReceiptCount("no-discount", ct));
        await replacement.StopAsync(ct);
    }

    [Fact]
    public async Task MapperThrownCancellationIsNodeFailureAndIndependentSqlPostingStillCompletes()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var child = ImmediateChild();
        var graph = OrcaCore.Dag.Dag.Define<Order>(DefinitionId.New(), DefinitionVersion.Initial);
        var rejected = graph.Node(DagNodeId.Create("rejected"), child.Reference)
            .MapInput(_ => throw new OperationCanceledException("Synthetic input selection cancelled."));
        var blocked = graph.Node(DagNodeId.Create("blocked"), child.Reference)
            .DependsOn(rejected).MapInput(c => c.RunInput with { Line = 1 });
        var independent = graph.Node(DagNodeId.Create("independent"), child.Reference)
            .MapInput(c => c.RunInput with { Line = 2 });
        var plan = graph.Build();
        using var first = BuildHost(c => c.AddWorkflow(child), ledger);
        using var second = BuildHost(c => c.AddWorkflow(child), ledger);
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var handle = Registry(first).Register(plan).GetHandleOrThrow();
        Registry(second).Register(plan).GetHandleOrThrow();
        var run = (await handle.StartOrGetAsync(new("mapper-cancelled", 700), StartIdempotencyKey.Create("mapper-cancelled"), ct)).GetHandleOrThrow();
        var terminal = await run.WaitForTerminalAsync(ct);
        Assert.Equal(DagRunStatus.Failed, terminal.Status);
        Assert.Equal(DagNodeStatus.Failed, terminal.Nodes[0].Status);
        Assert.Equal("DAG_INPUT_MAPPING_INVALID", terminal.Nodes[0].Failure?.Code);
        Assert.Null(terminal.Nodes[0].ChildInstanceId);
        Assert.Equal(DagNodeStatus.DependencyBlocked, terminal.Nodes[1].Status);
        Assert.Null(terminal.Nodes[1].ChildInstanceId);
        Assert.Equal(701, Assert.IsType<DagNodeOutputResult<int>.Available>(await run.GetOutputAsync(independent, ct)).Output);
        Assert.IsType<DagNodeOutputResult<int>.Unavailable>(await run.GetOutputAsync(blocked, ct));
        Assert.Equal(1L, await ReceiptCount("mapper-cancelled", ct));
        await second.StopAsync(ct);
        await first.StopAsync(ct);
    }

    [Fact]
    public async Task PerRunNodeCapKeepsFourPaymentWaitsAdmittedAcrossTwoIndependentRuns()
    {
        using var budget = Budget(100);
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var child = WaitingChild();
        var graph = OrcaCore.Dag.Dag.Define<Order>(DefinitionId.New(), DefinitionVersion.Initial);
        var nodes = Enumerable.Range(0, 4).Select(i => graph.Node(DagNodeId.Create($"line-{i}"), child.Reference)
            .MapInput(c => c.RunInput with { Line = i })).ToArray();
        var plan = graph.Build();
        using var first = BuildHost(c => c.AddWorkflow(child), ledger, limit: 2);
        using var second = BuildHost(c => c.AddWorkflow(child), ledger, limit: 2);
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var a = Registry(first).Register(plan).GetHandleOrThrow();
        var b = Registry(second).Register(plan).GetHandleOrThrow();
        var left = (await a.StartOrGetAsync(new("left-batch", 10), StartIdempotencyKey.Create("left-batch"), ct)).GetHandleOrThrow();
        var right = (await b.StartOrGetAsync(new("right-batch", 20), StartIdempotencyKey.Create("right-batch"), ct)).GetHandleOrThrow();

        var pair = await Task.WhenAll(Await(left, s => s.Nodes.Count(n => n.Status == DagNodeStatus.Running) >= 2, ct),
            Await(right, s => s.Nodes.Count(n => n.Status == DagNodeStatus.Running) >= 2, ct));
        Assert.All(pair, s =>
        {
            Assert.Equal(new[] { DagNodeStatus.Running, DagNodeStatus.Running, DagNodeStatus.Ready, DagNodeStatus.Ready },
                s.Nodes.Select(node => node.Status));
            Assert.Null(s.Nodes[2].ChildInstanceId);
            Assert.Null(s.Nodes[3].ChildInstanceId);
        });
        for (var i = 0; i < 4; i++)
        {
            var leftSnapshot = await Await(left, s => s.Nodes[i].Status == DagNodeStatus.Running, ct);
            var rightSnapshot = await Await(right, s => s.Nodes[i].Status == DagNodeStatus.Running, ct);
            await WaitForChildWait(first, child, leftSnapshot.Nodes[i], ct);
            await WaitForChildWait(second, child, rightSnapshot.Nodes[i], ct);
            await Approve(second, leftSnapshot.Nodes[i], new("left-batch", 10, i), ct);
            await Approve(first, rightSnapshot.Nodes[i], new("right-batch", 20, i), ct);
        }
        Assert.Equal(DagRunStatus.Succeeded, (await left.WaitForTerminalAsync(ct)).Status);
        Assert.Equal(DagRunStatus.Succeeded, (await right.WaitForTerminalAsync(ct)).Status);
        foreach (var node in nodes)
        {
            Assert.Equal(11, Assert.IsType<DagNodeOutputResult<int>.Available>(await left.GetOutputAsync(node, ct)).Output);
            Assert.Equal(21, Assert.IsType<DagNodeOutputResult<int>.Available>(await right.GetOutputAsync(node, ct)).Output);
        }
        Assert.Equal(4L, await ReceiptCount("left-batch", ct));
        Assert.Equal(4L, await ReceiptCount("right-batch", ct));
        await second.StopAsync(ct);
        await first.StopAsync(ct);
    }

    [Fact]
    public async Task RoleFreeWorkerJoinsCompletedSqlChildBeforeDagCoordinatorReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var waiting = WaitingChild();
        var final = ImmediateChild();
        var graph = OrcaCore.Dag.Dag.Define<Order>(DefinitionId.New(), DefinitionVersion.Initial);
        var approval = graph.Node(DagNodeId.Create("approval"), waiting.Reference).MapInput(c => c.RunInput);
        var booking = graph.Node(DagNodeId.Create("booking"), final.Reference).DependsOn(approval)
            .MapInput(c => c.RunInput with { Value = c.OutputOf(approval), Line = 1 });
        var plan = graph.Build();
        using var first = BuildHost(c => { c.AddWorkflow(waiting); c.AddWorkflow(final); }, ledger);
        await first.StartAsync(ct);
        var run = (await Registry(first).Register(plan).GetHandleOrThrow().StartOrGetAsync(
            new("offline-dag", 40), StartIdempotencyKey.Create("offline-dag"), ct)).GetHandleOrThrow();
        var started = await Await(run, s => s.Nodes[0].ChildInstanceId is not null, ct);
        await WaitForChildWait(first, waiting, started.Nodes[0], ct);
        await first.StopAsync(ct);
        using var survivor = BuildHost(c => { c.AddWorkflow(waiting); c.AddWorkflow(final); }, ledger, dag: false);
        await survivor.StartAsync(ct);
        await Approve(survivor, started.Nodes[0], new("offline-dag", 40), ct);
        var child = await survivor.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(waiting.Reference)
            .GetInstanceAsync(started.Nodes[0].ChildInstanceId!, ct);
        Assert.Equal(41, await child.WaitForOutputAsync(ct));
        using var replacement = BuildHost(c => { c.AddWorkflow(waiting); c.AddWorkflow(final); }, ledger);
        await replacement.StartAsync(ct);
        var reopened = await Registry(replacement).Register(plan).GetHandleOrThrow().GetRunAsync(run.RunId, ct);
        Assert.Equal(DagRunStatus.Succeeded, (await reopened.WaitForTerminalAsync(ct)).Status);
        Assert.Equal(42, Assert.IsType<DagNodeOutputResult<int>.Available>(await reopened.GetOutputAsync(booking, ct)).Output);
        Assert.Equal(2L, await ReceiptCount("offline-dag", ct));
        await replacement.StopAsync(ct);
        await survivor.StopAsync(ct);
    }

    [Fact]
    public async Task IndependentlyCancelledChildBlocksOnlyItsDescendantsAcrossWorkers()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var child = WaitingChild();
        var final = ImmediateChild();
        var graph = OrcaCore.Dag.Dag.Define<Order>(DefinitionId.New(), DefinitionVersion.Initial);
        var a = graph.Node(DagNodeId.Create("customer"), child.Reference).MapInput(c => c.RunInput);
        graph.Node(DagNodeId.Create("customer-booking"), final.Reference).DependsOn(a)
            .MapInput(c => c.RunInput with { Value = c.OutputOf(a), Line = 2 });
        var b = graph.Node(DagNodeId.Create("other-invoice"), child.Reference)
            .MapInput(c => c.RunInput with { Line = 1 });
        var plan = graph.Build();
        using var first = BuildHost(c => { c.AddWorkflow(child); c.AddWorkflow(final); }, ledger);
        using var second = BuildHost(c => { c.AddWorkflow(child); c.AddWorkflow(final); }, ledger);
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var run = (await Registry(first).Register(plan).GetHandleOrThrow().StartOrGetAsync(
            new("child-cancel", 100), StartIdempotencyKey.Create("child-cancel"), ct)).GetHandleOrThrow();
        var peer = await Registry(second).Register(plan).GetHandleOrThrow().GetRunAsync(run.RunId, ct);
        var admitted = await Await(peer, s => s.Nodes[0].ChildInstanceId is not null && s.Nodes[2].ChildInstanceId is not null, ct);
        await WaitForChildWait(second, child, admitted.Nodes[0], ct);
        await WaitForChildWait(second, child, admitted.Nodes[2], ct);
        var cancelled = await second.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(child.Reference)
            .GetInstanceAsync(admitted.Nodes[0].ChildInstanceId!, ct);
        await cancelled.RequestCancellationAsync(ct);
        await Approve(first, admitted.Nodes[2], new("child-cancel", 100, 1), ct);
        var terminal = await peer.WaitForTerminalAsync(ct);
        Assert.Equal(DagRunStatus.Failed, terminal.Status);
        Assert.Equal(new[] { DagNodeStatus.Failed, DagNodeStatus.DependencyBlocked, DagNodeStatus.Succeeded },
            terminal.Nodes.Select(node => node.Status));
        Assert.Equal("CHILD_CANCELLED", terminal.Nodes[0].Failure?.Code);
        Assert.Null(terminal.Nodes[1].ChildInstanceId);
        Assert.Equal(101, Assert.IsType<DagNodeOutputResult<int>.Available>(await peer.GetOutputAsync(b, ct)).Output);
        Assert.Equal(1L, await ReceiptCount("child-cancel", ct));
        await second.StopAsync(ct);
        await first.StopAsync(ct);
    }

    [Fact]
    public async Task BlockedMapperCannotDelayOtherRunsOrAdmitAChildAfterCancellation()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = ImmediateChild();
        var graph = OrcaCore.Dag.Dag.Define<Order>(DefinitionId.New(), DefinitionVersion.Initial);
        var node = graph.Node(DagNodeId.Create("booking"), child.Reference).MapInput(c =>
        {
            if (c.RunInput.Reference == "stuck-mapper")
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(35)))
                    throw new TimeoutException("Synthetic mapper gate was not released.");
            }
            return c.RunInput;
        });
        var plan = graph.Build();
        using var first = BuildHost(c => c.AddWorkflow(child), ledger, limit: 1);
        using var second = BuildHost(c => c.AddWorkflow(child), ledger, limit: 1);
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var a = Registry(first).Register(plan).GetHandleOrThrow();
        var b = Registry(second).Register(plan).GetHandleOrThrow();
        var stuck = (await a.StartOrGetAsync(new("stuck-mapper", 5), StartIdempotencyKey.Create("stuck-mapper"), ct)).GetHandleOrThrow();
        try
        {
            await entered.Task.WaitAsync(ct);
            var quick = (await a.StartOrGetAsync(new("fast-mapper", 20), StartIdempotencyKey.Create("fast-mapper"), ct)).GetHandleOrThrow();
            using var local = CancellationTokenSource.CreateLinkedTokenSource(ct);
            local.CancelAfter(TimeSpan.FromSeconds(10));
            Assert.Equal(DagRunStatus.Succeeded, (await quick.WaitForTerminalAsync(local.Token)).Status);
            Assert.Equal(21, Assert.IsType<DagNodeOutputResult<int>.Available>(await quick.GetOutputAsync(node, ct)).Output);
            var remote = await b.GetRunAsync(stuck.RunId, ct);
            Assert.Equal(DagCancellationRequestStatus.Requested, await remote.RequestCancellationAsync(ct));
            var cancelled = await remote.WaitForTerminalAsync(local.Token);
            Assert.Equal(DagRunStatus.Cancelled, cancelled.Status);
            Assert.Equal(DagNodeStatus.Cancelled, cancelled.Nodes[0].Status);
            Assert.Null(cancelled.Nodes[0].ChildInstanceId);
        }
        finally { release.Set(); }
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, ct);
        Assert.Equal(0L, await ReceiptCount("stuck-mapper", ct));
        Assert.Equal(1L, await ReceiptCount("fast-mapper", ct));
        await second.StopAsync(ct);
        await first.StopAsync(ct);
    }

    [Fact]
    public async Task ConcurrentDagStartReplaysOneRunAndTwoCommittedSettlementReceipts()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var child = ImmediateChild();
        var graph = OrcaCore.Dag.Dag.Define<Order>(DefinitionId.New(), DefinitionVersion.Initial);
        var a = graph.Node(DagNodeId.Create("prepare"), child.Reference).MapInput(c => c.RunInput);
        var b = graph.Node(DagNodeId.Create("post"), child.Reference).DependsOn(a)
            .MapInput(c => c.RunInput with { Line = 1, Value = c.OutputOf(a) });
        var plan = graph.Build();
        using var first = BuildHost(c => c.AddWorkflow(child), ledger);
        using var second = BuildHost(c => c.AddWorkflow(child), ledger);
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var definitions = new[] { Registry(first).Register(plan).GetHandleOrThrow(), Registry(second).Register(plan).GetHandleOrThrow() };
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i =>
            definitions[i % 2].StartOrGetAsync(new("concurrent-dag", 50), StartIdempotencyKey.Create("concurrent-dag"), ct).AsTask()));
        var accepted = results.Select(result => Assert.IsType<DagStartResult.Accepted>(result)).ToArray();
        Assert.Single(accepted, result => !result.WasExisting);
        Assert.Single(accepted.Select(result => result.Handle.RunId).Distinct());
        var run = accepted[0].Handle;
        var terminal = await run.WaitForTerminalAsync(ct);
        Assert.Equal(DagRunStatus.Succeeded, terminal.Status);
        Assert.Equal(52, Assert.IsType<DagNodeOutputResult<int>.Available>(await run.GetOutputAsync(b, ct)).Output);
        Assert.Equal(2L, await ReceiptCount("concurrent-dag", ct));
        Assert.Equal(2, ledger.Entries.Select(entry => entry.Operation).Distinct().Count());
        await second.StopAsync(ct);
        await first.StopAsync(ct);
    }

    [Fact]
    public async Task DagCancellationOfQueuedResourceChildRemovesDemandAndNeverAdmitsDependent()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var child = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Order>(value => value)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Dock, 2)),
                scope => scope.Then<PostReceipt>())
            .End(s => s.Value.Value).Build();
        var final = ImmediateChild();
        var graph = OrcaCore.Dag.Dag.Define<Order>(DefinitionId.New(), DefinitionVersion.Initial);
        var dock = graph.Node(DagNodeId.Create("dock"), child.Reference).MapInput(c => c.RunInput);
        graph.Node(DagNodeId.Create("ship"), final.Reference).DependsOn(dock)
            .MapInput(c => c.RunInput with { Line = 1, Value = c.OutputOf(dock) });
        var plan = graph.Build();
        using var first = BuildHost(c => { c.AddWorkflow(child); c.AddWorkflow(final); }, ledger);
        using var second = BuildHost(c => { c.AddWorkflow(child); c.AddWorkflow(final); }, ledger);
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var run = (await Registry(first).Register(plan).GetHandleOrThrow().StartOrGetAsync(
            new("queued-dag", 10), StartIdempotencyKey.Create("queued-dag"), ct)).GetHandleOrThrow();
        var peer = await Registry(second).Register(plan).GetHandleOrThrow().GetRunAsync(run.RunId, ct);
        var pools = second.Services.GetRequiredService<IDurableResourcePoolManagement>();
        using (var observation = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            observation.CancelAfter(TimeSpan.FromSeconds(15));
            while ((await pools.GetAsync(Dock, observation.Token)).QueuedRequestCount != 1)
                await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, observation.Token);
        }
        Assert.Equal(DagCancellationRequestStatus.Requested, await peer.RequestCancellationAsync(ct));
        var cancelled = await peer.WaitForTerminalAsync(ct);
        Assert.Equal(DagRunStatus.Cancelled, cancelled.Status);
        Assert.Equal(new[] { DagNodeStatus.Cancelled, DagNodeStatus.Cancelled }, cancelled.Nodes.Select(n => n.Status));
        Assert.Null(cancelled.Nodes[1].ChildInstanceId);
        var pool = await pools.GetAsync(Dock, ct);
        Assert.Equal(0, pool.QueuedRequestCount);
        Assert.Equal(0, pool.ReservedUnits);
        await pools.ResizeAsync(Dock, 2, ResourcePoolOperationId.Create("after-dag-stop"), ct);
        Assert.Equal(0L, await ReceiptCount("queued-dag", ct));
        await second.StopAsync(ct);
        await first.StopAsync(ct);
    }
}
