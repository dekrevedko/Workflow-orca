using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class DeadlineDispatchTests
{
    private static readonly TimeSpan Long = TimeSpan.FromDays(90);
    private static readonly StartIdempotencyKey Key = StartIdempotencyKey.Create("invoice");

    [Theory]
    [InlineData("chain")]
    [InlineData("loop")]
    [InlineData("items")]
    [InlineData("blocked")]
    public async Task Issue118_CompleteWithinCoversActiveSteps(string kind)
    {
        using var limit = Limit();
        var ct = limit.Token;
        var step = new Post { Block = kind == "blocked" };
        using var host = Ephemeral(step);
        var builder = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .CompleteWithin(TimeSpan.FromMilliseconds(350));
        var flow = kind switch
        {
            "chain" => builder.Then<Post>().Then<Post>().Then<Post>().End(s => s.Value).Build(),
            "loop" => builder.While(_ => true, b => b.Then<Post>()).End(s => s.Value).Build(),
            "items" => builder.ForEach<int, int, int>(_ => new[] { 1, 2, 3 }, ForEachOptions.Create(3, 1),
                i => i.Item, b => b.Then<Post>().Return(s => s.Value)).WhenAll((s, _) => s.Value).End(s => s.Value).Build(),
            _ => builder.Then<Post>().End(s => s.Value).Build()
        };
        var handle = host.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        try
        {
            var instance = (await handle.StartOrGetAsync(1, Key, ct)).GetHandleOrThrow();
            await step.Signalled.Task.WaitAsync(ct);
            Assert.Equal(WorkflowInstanceStatus.TimedOut, (await instance.GetSnapshotAsync(ct)).Status);
            Assert.InRange(step.Calls, 1, 2);
        }
        finally { step.Release.TrySetResult(); }
    }

    [Fact]
    public async Task Issue119_SlowTimerCannotBlockAnotherInstancesWakeup()
    {
        using var limit = Limit();
        var ct = limit.Token;
        var step = new Post { Block = true };
        using var host = Ephemeral(step);
        var registry = host.GetRequiredService<IWorkflowDefinitionRegistry>();
        var slow = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Delay(TimeSpan.FromMilliseconds(50)).Then<Post>().End(s => s.Value).Build();
        var fast = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(i => i).Delay(TimeSpan.FromMilliseconds(50)).End(s => s.Value).Build();
        var first = await registry.Register(slow).GetHandleOrThrow().StartOrGetAsync(1, Key, ct);
        try
        {
            await step.Entered.Task.WaitAsync(ct);
            var second = await registry.Register(fast).GetHandleOrThrow().StartOrGetAsync(2, StartIdempotencyKey.Create("fast"), ct);
            Assert.Equal(2, await second.WaitForOutputAsync(ct));
        }
        finally { step.Release.TrySetResult(); }
        Assert.Equal(1, await first.WaitForOutputAsync(ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Issue112_LongTimersCanBeArmedAndShortWorkCompletes(bool durable)
    {
        using var limit = Limit();
        var ct = limit.Token;
        var step = new Post();
        if (durable)
        {
            var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<int>(i => i).Then<Post>().WithStepTimeout(Long).End(s => s.Value).Build();
            using var host = Worker(flow, step);
            await host.StartAsync(ct);
            var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
            Assert.Equal(2, await (await handle.StartOrGetAsync(2, Key, ct)).WaitForOutputAsync(ct));
            await host.StopAsync(ct);
        }
        else
        {
            using var host = Ephemeral(step);
            var registry = host.GetRequiredService<IWorkflowDefinitionRegistry>();
            var flow = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
                .CompleteWithin(Long).Then<Post>().WithStepTimeout(Long).End(s => s.Value).Build();
            var handle = registry.Register(flow).GetHandleOrThrow();
            Assert.Equal(2, await (await handle.StartOrGetAsync(2, Key, ct)).WaitForOutputAsync(ct));
            var delayed = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
                .Delay(Long).End(s => s.Value).Build();
            var waiting = await registry.Register(delayed).GetHandleOrThrow().StartOrGetAsync(1, StartIdempotencyKey.Create("delayed"), ct);
            Assert.Equal(WorkflowInstanceStatus.Waiting, (await waiting.GetHandleOrThrow().GetSnapshotAsync(ct)).Status);
        }
    }

    [Fact]
    public async Task Issue94_WorkflowDeadlineCancelsActiveBody()
    {
        // Successive hosts share the empty throttle lease. Neither can consume it.
        await DurableTimeoutAsync(false);
        await DurableTimeoutAsync(false);
    }

    [Fact]
    public Task Issue98_LastLeasedTimeoutFencesLateBodyAndRetainsCapacity() => DurableTimeoutAsync(true);

    private static async Task DurableTimeoutAsync(bool leased)
    {
        using var limit = Limit();
        var ct = limit.Token;
        var step = new Post { Block = true, IgnoreCancellation = leased };
        var duration = TimeSpan.FromMilliseconds(800);
        var builder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("posting")));
        var flow = (leased ? builder.AcquireResources(request, b => b.Then<Post>().WithStepTimeout(duration))
            : builder.CompleteWithin(duration).Then<Post>().Then<Post>()).End(s => s.Value).Build();
        using var host = Worker(flow, step);
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var first = Task.Run(async () => (await handle.StartOrGetAsync(1, Key, ct)).GetHandleOrThrow(), ct);
        var expected = leased ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.TimedOut;
        try
        {
            await step.Entered.Task.WaitAsync(ct);
            await step.Signalled.Task.WaitAsync(ct);
            var instance = await first.WaitAsync(ct);
            await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () => await instance.WaitForOutputAsync(ct));
            var snapshot = await instance.GetSnapshotAsync(ct);
            Assert.True(expected == snapshot.Status, $"Expected {expected}, received {snapshot.Status} {snapshot.Failure?.Code} {snapshot.Failure?.Message}");
            if (leased)
            {
                Assert.Equal("WF-STEP-TIMEOUT", snapshot.Failure?.Code);
                var next = await handle.StartOrGetAsync(2, StartIdempotencyKey.Create("next"), ct);
                Assert.Equal(WorkflowInstanceStatus.Waiting, (await next.GetHandleOrThrow().GetSnapshotAsync(ct)).Status);
            }
            Assert.Equal(1, step.Calls);
            Assert.Equal(0, step.Completed);
        }
        finally { step.Release.TrySetResult(); }
        await step.Exited.Task.WaitAsync(ct);
        Assert.Equal(expected, (await (await first).GetSnapshotAsync(ct)).Status);
        Assert.Equal(leased ? 1 : 0, step.Completed);
        await host.StopAsync(ct);
    }

    private static ServiceProvider Ephemeral(Post step)
    {
        var services = new ServiceCollection();
        services.AddSingleton(step);
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            TransientPools = []
        });
        return services.BuildServiceProvider();
    }

    private static CancellationTokenSource Limit()
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        return limit;
    }

    private static IHost Worker(DurableWorkflowDefinition<int, int> flow, Post step)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton(step);
        builder.Services.AddOrcaCoreInMemoryDurableProvider();
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("settlements"),
                Pools = [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("posting"), 1, TimeSpan.FromMinutes(5))]
            }
        }).AddWorkflow(flow);
        return builder.Build();
    }

    private sealed class Post : IStep<int>
    {
        public bool Block { get; init; }
        public bool IgnoreCancellation { get; init; }
        public int Calls;
        public int Completed;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Signalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            using var registration = token.Register(() => Signalled.TrySetResult());
            Entered.TrySetResult();
            try
            {
                if (IgnoreCancellation) await Release.Task;
                else if (Block) await Release.Task.WaitAsync(token);
                else await Task.Delay(TimeSpan.FromMilliseconds(250), context.TimeProvider, token);
                Interlocked.Increment(ref Completed);
                return new StepResult.Completed();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Signalled.TrySetResult();
                throw;
            }
            finally { Exited.TrySetResult(); }
        }
    }
}
