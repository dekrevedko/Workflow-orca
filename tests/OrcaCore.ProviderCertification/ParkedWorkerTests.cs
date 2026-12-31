using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using OrcaCore.Provider.Abstractions;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ParkedWorkerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public Task ParkedItemsRetainDagWindowAndFreePaths(bool local) =>
        ParkedWorkerCertification.VerifyCompositionAsync(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(),
            local, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public Task LocalParkedVisitsLeaveWorkersForUnrelatedWork(bool hosted) =>
        ParkedWorkerCertification.VerifyAsync(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(),
            hosted, TestContext.Current.CancellationToken, local: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-705")]
    public Task Issue126_ParkedVisitsLeaveWorkersForUnrelatedWork(bool hosted) =>
        ParkedWorkerCertification.VerifyAsync(new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), hosted, TestContext.Current.CancellationToken);
}

public static class ParkedWorkerCertification
{
    // Pair with HostedPolicyTests.Issue126_EightInstancesCanAdvanceInOnePumpDespiteSmallerPerInstanceLimit.
    // The same eight workers receive eight resumptions, but only two may hold the orders resource.
    public static async Task VerifyAsync(IServiceCollection provider, bool hosted, CancellationToken token, bool local = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = budget.Token;
        var orders = ExecutionResourceName.Create("orders-db");
        var ready = WorkflowEventContract<int>.Create(EventName.Create("ready"), EventContractVersion.Initial);
        var limited = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x).Wait(ready, s => CorrelationId.Create($"job-{s.Value}"))
            .Then<Save>().UsingResource(orders).End(s => s.Value).Build();
        var unrelated = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x).Wait(ready, s => CorrelationId.Create($"job-{s.Value}"))
            .Then<Notify>().End(s => s.Value).Build();
        var save = new Save();
        var notify = new Notify();
        using var host = new HostBuilder().ConfigureServices((_, services) =>
        {
            foreach (var descriptor in provider) services.Add(descriptor);
            services.AddSingleton(save);
            services.AddSingleton(notify);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("orders"), Pools = [] },
                ExecutionResources = ExecutionResourceCatalog.Create(c =>
                    (local ? c.For(orders).OnThisHost() : c.For(orders).Distributed()).MaxConcurrent(2))
            }).AddWorkflow(limited).AddWorkflow(unrelated);
        }).Build();
        var services = host.Services;
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var authority = (IInstanceAuthorityStore)store;
        // Prepare the real provider before any scheduler can consume the batch.
        var initializer = services.GetServices<IHostedService>().SingleOrDefault(s => s.GetType().Assembly == store.GetType().Assembly);
        if (initializer is not null) await initializer.StartAsync(ct);
        var registry = services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var batch = registry.GetRequiredHandle(limited.Reference);
        var ninth = registry.GetRequiredHandle(unrelated.Reference);
        var pump = services.GetRequiredService<DurableContinuationPump>();
        Assert.Equal(8, pump.AvailableWorkers);

        var callback = new ServiceCollection();
        callback.AddSingleton(services.GetRequiredService<IDurableProviderRole>());
        callback.AddSingleton(store);
        callback.AddSingleton(services.GetRequiredService<IWorkflowProjectionStore>());
        callback.AddSingleton(services.GetRequiredService<IWorkflowInboxStore>());
        callback.AddOrcaCoreEventReader(ready);
        callback.AddOrcaCoreDurableEventIngress();
        await using var ingress = callback.BuildServiceProvider();
        var events = ingress.GetRequiredService<IWorkflowEventIngress>();
        var jobs = new List<WorkflowInstanceHandle<int>>();
        for (var n = 0; n < 9; n++)
        {
            var handle = n == 8 ? ninth : batch;
            jobs.Add((await handle.StartOrGetAsync(n, StartIdempotencyKey.Create($"job-{n}"), ct)).GetHandleOrThrow());
            if (hosted && n < 8) await ResumeAsync(n);
        }

        async Task ResumeAsync(int n)
        {
            var message = WorkflowInboundEvent<int>.Create(ready, EventId.Create($"resume-{n}"),
                CorrelationId.Create($"job-{n}"), null, TimeProvider.System.GetUtcNow(),
                new WorkflowEventRoute.Direct(jobs[n].InstanceId), n);
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await events.AcceptAsync(message, ct));
        }

        Task<int> PumpAsync(int count = 8) =>
            pump.PumpOnceAsync(new(count, TimeProvider.System.GetUtcNow(), TimeSpan.FromMinutes(1)), ct);

        var holders = new List<Task<int>>();
        try
        {
            if (hosted)
            {
                // All eight compete from the start. The live scheduler also services
                // discovery when a short shared visit yields before physical entry.
                await host.StartAsync(ct);
                await save.TwoEntered.Task.WaitAsync(ct);
            }
            else
            {
                // A one-shot pump has no recovery loop. Establish each holder in a
                // separate visit before offering the six competing continuations.
                for (var n = 0; n < 2; n++)
                {
                    await ResumeAsync(n);
                    var entered = n == 0 ? save.FirstEntered.Task : save.TwoEntered.Task;
                    while (true)
                    {
                        var visit = PumpAsync(1);
                        if (await Task.WhenAny(entered, visit).WaitAsync(ct) == entered)
                        {
                            holders.Add(visit);
                            break;
                        }
                        await visit;
                        await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
                    }
                }
                for (var n = 2; n < 8; n++) await ResumeAsync(n);
                await PumpAsync().WaitAsync(ct);
            }
            // Do not offer the ninth job until each of the other six has its own durable wait.
            var parked = Enumerable.Range(0, 8).Except(save.Calls).ToArray();
            Assert.Equal(6, parked.Length);
            foreach (var n in parked)
            {
                while (!await authority.UpdateAuthorityAsync(jobs[n].InstanceId.Value,
                    (row, _) => row.OrdinaryWaits?.Count == 1, ct))
                {
                    Assert.DoesNotContain(n, save.Calls);
                    if (!hosted) await PumpAsync().WaitAsync(ct);
                    await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
                }
            }
            if (!hosted) Assert.Equal(6, pump.AvailableWorkers);
            await ResumeAsync(8);
            // A pump counts continuation records, including older notifications for
            // parked jobs. Check the ninth workflow itself and refuse any wait on orders.
            while (true)
            {
                if (!hosted) await PumpAsync().WaitAsync(ct);
                var state = await authority.UpdateAuthorityAsync(jobs[8].InstanceId.Value,
                    (row, _) => (row.Terminal, row.OrdinaryWaits), ct);
                Assert.Null(state.OrdinaryWaits);
                if (state.Terminal) break;
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
            }
            Assert.Equal(8, await jobs[8].WaitForOutputAsync(ct));
            Assert.Equal(1, notify.Calls);
            Assert.Equal(2, save.Calls.Count);
            Assert.Equal(2, save.Active);

            save.Release.TrySetResult();
            if (!hosted)
            {
                await Task.WhenAll(holders).WaitAsync(ct);
                holders.Clear();
                Assert.Equal(8, pump.AvailableWorkers);
                // Let the ordinary recovery scanner resume the six waits after manual dispatch.
                await host.StartAsync(ct);
            }
            for (var n = 0; n < jobs.Count; n++)
            {
                Assert.Equal(n, await jobs[n].WaitForOutputAsync(ct));
                var row = await authority.UpdateAuthorityAsync(jobs[n].InstanceId.Value,
                    (value, _) => (value.Terminal, value.OrdinaryWaits), ct);
                Assert.True(row.Terminal);
                Assert.Null(row.OrdinaryWaits);
            }
            Assert.Equal(Enumerable.Range(0, 8), save.Calls.Order());
            Assert.Equal(1, notify.Calls);
            Assert.Equal(0, save.Active);
        }
        finally
        {
            save.Release.TrySetResult();
            try
            {
                // Preserve the original failure if the test deadline has already fired.
                if (!ct.IsCancellationRequested) await Task.WhenAll(holders).WaitAsync(token);
            }
            finally { await host.StopAsync(token); }
        }
        Assert.Equal(8, pump.AvailableWorkers);
    }

    public static async Task VerifyCompositionAsync(IServiceCollection provider, bool local, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = budget.Token;
        var orders = ExecutionResourceName.Create("orders-db");
        var holder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<Save>().UsingResource(orders).End(s => s.Value).Build();
        var side = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Then<Notify>().End(s => s.Value).Build();
        // Exercise both ways of reaching two active items. An item parked on orders still holds its membership.
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n)
            .ForEach<int, int, int>(s => [s.Value, s.Value + 1, s.Value + 2, s.Value + 3],
                ForEachOptions.Create(4, local ? 3 : 2), item => item.Item, body =>
                {
                    body.Then<BeginItem>();
                    body.If(s => s.Value % 10 == 1, branch => branch.Then<Notify>());
                    body.If(s => s.Value % 10 != 1, branch => branch.Then<Save>().UsingResource(orders));
                    body.Return(s => s.Value);
                })
            .WhenAll((_, items) => items.Sum(item => item.Result)).End(s => s.Value).Build();
        var graph = OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var a = graph.Node(DagNodeId.Create("one"), child.Reference).MapInput(_ => 10);
        var b = graph.Node(DagNodeId.Create("two"), child.Reference).MapInput(_ => 20);
        var c = graph.Node(DagNodeId.Create("three"), child.Reference).MapInput(_ => 30);
        var save = new Save();
        var notify = new Notify();
        var begin = new BeginItem();
        using var host = new HostBuilder().ConfigureServices((_, services) =>
        {
            foreach (var descriptor in provider) services.Add(descriptor);
            services.AddSingleton(save);
            services.AddSingleton(begin);
            services.AddSingleton(notify);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = local ? 2 : 3, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("composition"), Pools = [] },
                ExecutionResources = ExecutionResourceCatalog.Create(builder =>
                    (local ? builder.For(orders).OnThisHost() : builder.For(orders).Distributed()).MaxConcurrent(1))
            }).AddWorkflow(holder).AddWorkflow(child).AddWorkflow(side);
            services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });
        }).Build();
        await host.StartAsync(ct);
        var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var authority = (IInstanceAuthorityStore)host.Services.GetRequiredService<IWorkflowEventStore>();
        var dag = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
        var blocker = registry.GetRequiredHandle(holder.Reference).StartOrGetAsync(0, StartIdempotencyKey.Create("holder"), ct);
        try
        {
            await save.FirstEntered.Task.WaitAsync(ct);
            var run = (await dag.StartOrGetAsync(1, StartIdempotencyKey.Create("orders"), ct)).GetHandleOrThrow();
            while (true)
            {
                var snapshot = await run.GetSnapshotAsync(ct);
                Assert.Equal(DagRunStatus.Running, snapshot.Status);
                var started = snapshot.Nodes.Where(n => n.ChildInstanceId is not null).ToArray();
                Assert.InRange(started.Length, 0, 2);
                var parked = 0;
                foreach (var node in started)
                {
                    Assert.Equal(DagNodeStatus.Running, node.Status);
                    var waits = await authority.UpdateAuthorityAsync(node.ChildInstanceId!.Value,
                        (row, _) => row.OrdinaryWaits?.Values.ToArray() ?? [], ct);
                    Assert.InRange(waits.Length, 0, 2);
                    Assert.Equal(waits.Length, waits.Select(wait => wait.Id).Distinct().Count());
                    parked += waits.Length;
                }
                if (parked == 4 && Volatile.Read(ref notify.Calls) == 2) break;
                await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
            }
            Assert.Equal([0], save.Calls.ToArray());
            // The second member completed and admitted a third. Two parked members now
            // prevent the fourth from starting, and both children keep their DAG slots.
            Assert.Equal([10, 11, 12, 20, 21, 22], begin.Calls.Order());
            var independent = (await registry.GetRequiredHandle(side.Reference)
                .StartOrGetAsync(42, StartIdempotencyKey.Create("other"), ct)).GetHandleOrThrow();
            Assert.Equal(42, await independent.WaitForOutputAsync(ct));
            Assert.Equal(3, Volatile.Read(ref notify.Calls));
            Assert.Equal(1, Volatile.Read(ref save.Active));
            save.Release.TrySetResult();
            Assert.Equal(0, await (await blocker).GetHandleOrThrow().WaitForOutputAsync(ct));
            var terminal = await run.WaitForTerminalAsync(ct);
            Assert.Equal(DagRunStatus.Succeeded, terminal.Status);
            Assert.All(terminal.Nodes, n => Assert.Equal(DagNodeStatus.Succeeded, n.Status));
            foreach (var (node, expected) in new[] { (a, 46), (b, 86), (c, 126) })
                Assert.Equal(expected, Assert.IsType<DagNodeOutputResult<int>.Available>(
                    await run.GetOutputAsync(node, ct)).Output);
            Assert.Equal([0, 10, 12, 13, 20, 22, 23, 30, 32, 33], save.Calls.Order());
            Assert.Equal([10, 11, 12, 13, 20, 21, 22, 23, 30, 31, 32, 33], begin.Calls.Order());
            Assert.Equal(4, notify.Calls);
            Assert.Equal(0, save.Active);
            foreach (var node in terminal.Nodes)
                Assert.True(await authority.UpdateAuthorityAsync(node.ChildInstanceId!.Value,
                    (row, _) => row.Terminal && row.OrdinaryWaits is null, ct));
        }
        finally
        {
            save.Release.TrySetResult();
            await host.StopAsync(token);
        }
    }

    private sealed class BeginItem : IStep<int>
    {
        public readonly ConcurrentQueue<int> Calls = new();
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Calls.Enqueue(context.State);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Save : IStep<int>
    {
        public readonly TaskCompletionSource FirstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource TwoEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<int> Calls = new();
        public int Active;

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Calls.Enqueue(context.State);
            if (Interlocked.Increment(ref Active) == 1) FirstEntered.TrySetResult();
            else TwoEntered.TrySetResult();
            try { await Release.Task.WaitAsync(token); }
            finally { Interlocked.Decrement(ref Active); }
            return new StepResult.Completed();
        }
    }

    private sealed class Notify : IStep<int>
    {
        public int Calls;
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
