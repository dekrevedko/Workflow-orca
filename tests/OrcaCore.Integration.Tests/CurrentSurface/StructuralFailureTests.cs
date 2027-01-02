using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class StructuralFailureTests
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(15);
    private static readonly StartIdempotencyKey Key = StartIdempotencyKey.Create("settlement");

    [Theory]
    [InlineData("if", false)]
    [InlineData("while", false)]
    [InlineData("end", false)]
    [InlineData("if", true)]
    [InlineData("while", true)]
    [InlineData("end", true)]
    public async Task Issue110_EphemeralSelectorFailureSettlesAcrossSuspension(string site, bool suspend)
    {
        using var limit = Limit();
        var ct = limit.Token;
        var services = new ServiceCollection();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            TransientPools = []
        });
        using var host = services.BuildServiceProvider();
        var builder = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        if (suspend) builder.Delay(Pause);
        if (site == "if") builder.If(_ => throw Fault(), b => b.Delay(Pause));
        if (site == "while") builder.While(_ => throw Fault(), b => b.Delay(Pause));
        var flow = builder.End(s => site == "end" ? throw Fault() : s.Value).Build();
        var handle = host.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var instance = (await handle.StartOrGetAsync(1, Key, ct)).GetHandleOrThrow();
        var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () => await instance.WaitForOutputAsync(ct));
        Verify(error.Failure, "WF-STEP-UNHANDLED");
        Assert.Equal(WorkflowInstanceStatus.Failed, (await instance.GetSnapshotAsync(ct)).Status);
    }

    [Theory]
    [InlineData("if")]
    [InlineData("while")]
    [InlineData("end")]
    [InlineData("items")]
    [InlineData("projector")]
    [InlineData("limit")]
    [InlineData("branch")]
    public async Task Issue109_DurableStructuralFailureCommitsAtItsInstruction(string site)
    {
        using var limit = Limit();
        var ct = limit.Token;
        var builder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        if (site == "if") builder.If(_ => throw Fault(), b => b.Delay(Pause));
        if (site == "while") builder.While(_ => throw Fault(), b => b.Delay(Pause));
        if (site is "items" or "projector" or "limit")
            builder = builder.ForEach<int, int, int>(_ => site == "items" ? throw Fault() : new[] { 1, 2 },
                ForEachOptions.Create(site == "limit" ? 1 : 3, 1),
                i => site == "projector" ? throw Fault() : i.Item, b => b.Return(s => s.Value))
                .WhenAll((s, _) => s.Value);
        if (site == "branch")
            builder = builder.Parallel<int>(branches => branches
                .Branch<int>(AuthoredBranchId.Create("sound"), s => s.Value, b => b.Return(s => s.Value))
                .Branch<int>(AuthoredBranchId.Create("broken"), _ => throw Fault(), b => b.Return(s => s.Value)))
                .WhenAll((s, _) => s.Value);
        var flow = builder.End(s => site == "end" ? throw Fault() : s.Value).Build();
        using var host = Worker(flow, new Post());
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await handle.StartOrGetAsync(1, Key, ct)).GetHandleOrThrow();
        var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () => await instance.WaitForOutputAsync(ct));
        Verify(error.Failure, site == "limit" ? "SFE-LIMIT-001" : "WF-STEP-UNHANDLED");
        Assert.Equal(WorkflowInstanceStatus.Failed, (await instance.GetSnapshotAsync(ct)).Status);
        await host.StopAsync(ct);
    }

    [Theory]
    [InlineData("root", "return")]
    [InlineData("root", "throw")]
    [InlineData("root", "io")]
    [InlineData("lease", "return")]
    [InlineData("lease", "throw")]
    [InlineData("lease", "io")]
    [InlineData("branch", "return")]
    public async Task DurableStepFailureKeepsItsCodeAndMessage(string position, string mode)
    {
        using var limit = Limit();
        var ct = limit.Token;
        var pool = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("posting")));
        var builder = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        if (position == "root") builder.Then<Post>();
        if (position == "lease") builder.AcquireResources(pool, body => body.Then<Post>());
        if (position == "branch")
            builder = builder.Parallel<int>(branches => branches
                .Branch<int>(AuthoredBranchId.Create("order"), s => s.Value, b => b.Then<Post>().Return(s => s.Value))
                .Branch<int>(AuthoredBranchId.Create("peer"), s => s.Value, b => b.Return(s => s.Value)))
                .WhenAll((s, _) => s.Value);
        var flow = builder.End(s => s.Value).Build();
        using var host = Worker(flow, new Post(mode));
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await handle.StartOrGetAsync(1, Key, ct)).GetHandleOrThrow();
        var failure = (await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(
            async () => await instance.WaitForOutputAsync(ct))).Failure;
        Assert.NotNull(failure);
        Assert.Equal(mode == "io" ? "WF-STEP-UNHANDLED" : "WF-LEGACY-LIFECYCLE", failure.Code);
        Assert.Equal("Order: bad", failure.Message);
        Assert.Empty(failure.Causes);
        Assert.NotEqual("workflow:$", failure.AuthoredLocation.Value);
        // The committed summary feeds the lifecycle outbox, telemetry and DAG observation.
        var projection = await host.Services.GetRequiredService<IWorkflowProjectionStore>().GetAsync(instance.InstanceId, ct);
        Assert.Equal($"{failure.Code}: Order: bad", projection.Value.ErrorSummary);
        await host.StopAsync(ct);
    }

    [Fact]
    public async Task Issue106_RootRejectionKeepsTypedDetailsAndSettlesTheKey()
    {
        using var limit = Limit();
        var ct = limit.Token;
        var step = new Post();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .AcquireResources(_ => ResourceLeaseRequest.Create(
                ResourceLeaseRequirement.Require(ResourcePoolName.Create("zeta")),
                ResourceLeaseRequirement.Require(ResourcePoolName.Create("alpha"))), b => b.Then<Post>())
            .End(s => s.Value).Build();
        using var host = Worker(flow, step);
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var failure = await Assert.ThrowsAsync<ResourcePoolNotConfiguredException>(
            async () => await handle.StartOrGetAsync(1, Key, ct));
        Assert.Equal(["alpha", "zeta"], failure.MissingPools.Select(pool => pool.Value));
        var replay = (await handle.StartOrGetAsync(1, Key, ct)).GetHandleOrThrow();
        var snapshot = await replay.GetSnapshotAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, snapshot.Status);
        Assert.Equal(failure.Code, snapshot.Failure?.Code);
        Assert.Empty(step.Postings);
        await host.StopAsync(ct);
    }

    [Fact]
    public Task Issue106_MissingDynamicPoolFailsOnlyRequestingItem() => BatchAsync(true);

    [Fact]
    public Task Issue109_ThrowingReturnFailsOnlyRequestingItem() => BatchAsync(false);

    private static async Task BatchAsync(bool missingPool)
    {
        using var limit = Limit();
        var ct = limit.Token;
        var step = new Post();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i)
            .ForEach<int, int, int>(_ => new[] { 1, 2, 3 }, ForEachOptions.Create(3, 1), i => i.Item, b =>
            {
                if (missingPool)
                    b.AcquireResources(s => ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(
                        ResourcePoolName.Create(s.Value == 2 ? "unknown" : "posting"))), body => body.Then<Post>());
                else b.Then<Post>();
                b.Return(s => !missingPool && s.Value == 2 ? throw Fault() : s.Value);
            })
            .WhenAllOutcomes((_, results) =>
            {
                var failed = Assert.Single(results.OfType<ForEachItemOutcome<int>.Failed>());
                Assert.Equal(1, failed.Index);
                Verify(failed.Failure, missingPool ? "WF-RESOURCE-POOL-NOT-CONFIGURED" : "WF-STEP-UNHANDLED");
                return results.Count;
            }).End(s => s.Value).Build();
        using var host = Worker(flow, step);
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var started = await handle.StartOrGetAsync(42, Key, ct);
        Assert.Equal(3, await started.WaitForOutputAsync(ct));
        Assert.Equal(missingPool ? new[] { 1, 3 } : new[] { 1, 2, 3 }, step.Postings.ToArray());
        await host.StopAsync(ct);
    }

    private static void Verify(WorkflowFailure? failure, string code)
    {
        Assert.NotNull(failure);
        Assert.Equal(code, failure.Code);
        Assert.NotEqual("workflow:$", failure.AuthoredLocation.Value);
        if (code == "WF-STEP-UNHANDLED") Assert.Contains("invalid settlement", failure.Message);
    }

    private static Exception Fault() => new InvalidOperationException("invalid settlement");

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

    private sealed class Post(string mode = "") : IStep<int>
    {
        public ConcurrentQueue<int> Postings { get; } = new();
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Postings.Enqueue(context.State);
            if (mode == "return")
                return ValueTask.FromResult<StepResult>(new StepResult.Failed(new WorkflowLifecycleException("Order: bad")));
            if (mode == "throw") throw new WorkflowLifecycleException("Order: bad");
            if (mode == "io") throw new IOException("Order: bad");
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
