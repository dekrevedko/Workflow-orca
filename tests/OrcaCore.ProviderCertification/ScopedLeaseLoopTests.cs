using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ScopedLeaseLoopTests
{
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullyExitedLeaseCanBeAcquiredInNextWhileIteration(bool ambiguous)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock(DateTimeOffset.UtcNow);
        var pool = ResourcePoolName.Create("loop-scope");
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(_ => 0)
            .While(state => state.Value < 2, iteration => iteration
                .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool)), lease => lease
                    .Then<Increment>().WithRetry(2).WithStepTimeout(AttemptLimit)))
            .End(state => state.Value).Build();
        var registrations = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider();
        registrations.AddSingleton<TimeProvider>(clock.TimeProvider);
        registrations.AddSingleton(new Increment(ambiguous, clock));
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("loop-scope"),
                Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromHours(1))]
            }
        }).AddWorkflow(definition);
        await using var services = registrations.BuildServiceProvider();
        var facade = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var run = (await facade.StartOrGetAsync(0, StartIdempotencyKey.Create("loop-lease"), token)).GetHandleOrThrow();
        var runtime = services.GetRequiredService<DurableWorkflowRuntime>();
        var pools = services.GetRequiredService<IResourcePoolStore>();
        if (ambiguous)
        {
            // A detached predecessor blocks before acquisition, including at a loop back-edge.
            for (var i = 0; i < 12; i++)
                await runtime.DriveAsync(run.InstanceId, token);
            var pending = (await pools.GetPoolAsync(pool.Value, token)).Value;
            var held = Assert.Single(pending.HeldTickets);
            Assert.Equal(run.InstanceId, held.HolderInstanceId);
            Assert.Empty(pending.QueuedWaiters);
            var detached = new List<DurableResourceLeaseObligationSnapshot>();
            await foreach (var obligation in services.GetRequiredService<IDurableResourceLeaseDiagnostics>().EnumerateOutstandingAsync(token))
                if (obligation.Status == DurableResourceLeaseObligationStatus.Quarantined)
                    detached.Add(obligation);
            var original = Assert.Single(detached);
            Assert.Equal(run.InstanceId, original.InstanceId);
            Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
                await services.GetRequiredService<IDurableResourceLeaseRecovery>().ConfirmProtectedWorkStoppedAsync(
                    original.ProtectionToken, StopConfirmationId.Create("first-loop-proven-stopped"), token));
        }
        for (var i = 0; i < 12 && (await run.GetSnapshotAsync(token)).Status != WorkflowInstanceStatus.Completed; i++)
            await runtime.DriveAsync(run.InstanceId, token);

        var history = await services.GetRequiredService<IWorkflowEventStore>()
            .LoadTailAsync(new(run.InstanceId), StreamVersion.Empty, token);
        Assert.Empty(history.OfType<WorkflowParkedEvent>());
        Assert.Equal(WorkflowInstanceStatus.Completed, (await run.GetSnapshotAsync(token)).Status);
        Assert.Equal(2, await run.WaitForOutputAsync(token));
        var acquired = history.OfType<WorkflowResourcePoolAcquiredEvent>().ToArray();
        var released = history.OfType<WorkflowResourcePoolReleasedEvent>().ToArray();
        Assert.Equal(2, acquired.Length);
        Assert.NotEqual(acquired[0].HolderKey, acquired[1].HolderKey);
        Assert.Equal(acquired.Select(lease => lease.HolderKey), released.Select(lease => lease.HolderKey));
        Assert.Equal(acquired[0].Tickets, released[0].Tickets);
        Assert.Equal(acquired[1].Tickets, released[1].Tickets);
        var transitions = history.Where(item => item is WorkflowResourcePoolAcquiredEvent or WorkflowResourcePoolReleasedEvent);
        Assert.Equal([acquired[0], released[0], acquired[1], released[1]], transitions);
        var settled = (await pools.GetPoolAsync(pool.Value, token)).Value;
        Assert.Empty(settled.HeldTickets);
        Assert.Empty(settled.QueuedWaiters);
    }

    [Fact]
    public async Task UnattestedRetryOnSameWorkerPreservesUncertaintyUntilConfirmed()
    {
        var token = TestContext.Current.CancellationToken;
        var pool = ResourcePoolName.Create("untimed-retry");
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(_ => 0)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool)),
                lease => lease.Then<RetryOnce>().WithRetry(2))
            .End(state => state.Value).Build();
        var registrations = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider();
        var step = new RetryOnce();
        registrations.AddSingleton(step);
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("untimed-retry"),
                Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromHours(1))]
            }
        }).AddWorkflow(definition);
        await using var services = registrations.BuildServiceProvider();
        var facade = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var run = (await facade.StartOrGetAsync(0, StartIdempotencyKey.Create("untimed"), token)).GetHandleOrThrow();
        var runtime = services.GetRequiredService<DurableWorkflowRuntime>();
        for (var i = 0; i < 12 && (await run.GetSnapshotAsync(token)).Status != WorkflowInstanceStatus.Completed; i++)
            await runtime.DriveAsync(run.InstanceId, token);

        Assert.Equal([1, 2], step.Attempts);
        Assert.Single(step.Tokens.Distinct());
        Assert.Equal(WorkflowInstanceStatus.Completed, (await run.GetSnapshotAsync(token)).Status);
        Assert.Equal(2, await run.WaitForOutputAsync(token));
        var pools = services.GetRequiredService<IResourcePoolStore>();
        var held = (await pools.GetPoolAsync(pool.Value, token)).Value;
        Assert.Single(held.HeldTickets);
        Assert.Empty(held.QueuedWaiters);
        var original = step.Tokens[0];
        var snapshot = await services.GetRequiredService<IDurableResourceLeaseDiagnostics>().GetAsync(original, token);
        Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, snapshot?.Status);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await services.GetRequiredService<IDurableResourceLeaseRecovery>().ConfirmProtectedWorkStoppedAsync(
                original, StopConfirmationId.Create("retry-proven-stopped"), token));
        var settled = (await pools.GetPoolAsync(pool.Value, token)).Value;
        Assert.Empty(settled.HeldTickets);
        Assert.Empty(settled.QueuedWaiters);
    }

    private sealed class RetryOnce : IStep<int>
    {
        public List<int> Attempts { get; } = [];
        public List<LeaseProtectionToken> Tokens { get; } = [];

        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            Attempts.Add(context.Execution.AttemptNumber);
            Tokens.Add(context.ResourceLease!.ProtectionToken);
            if (context.Execution.AttemptNumber == 1)
                throw new InvalidOperationException("Transaction rolled back.");
            context.ReplaceState(context.Execution.AttemptNumber);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class Increment(bool ambiguous, Clock clock) : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            Assert.NotNull(context.ResourceLease);
            if (ambiguous && context.State == 0 && context.Execution.AttemptNumber == 1)
                clock.Advance(AttemptLimit);
            else
                context.ReplaceState(context.State + 1);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
