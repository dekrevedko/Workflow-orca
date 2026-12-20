using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Hosting;
using OrcaCore.Engine.Ephemeral.Execution;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Execution;

public sealed class StructuredFiberExecutionPublicTests
{
    private static readonly EventName StartWork = EventName.Create("structured-start");
    private static readonly EventName Continue = EventName.Create("structured-continue");
    private static readonly EventName Ready = EventName.Create("structured-ready");
    private static readonly CorrelationId WaitCorrelation =
        CorrelationId.Create("structured-wait");

    [Fact]
    public async Task SelectedParallel_ZeroBackoffRetryRunsSiblingBeforeNextAttempt()
    {
        var trace = new ConcurrentQueue<string>();
        var retry = new RetryOnceStep(trace);
        using var provider = CreateProvider(
            services => services.AddSingleton(retry),
            pathCeiling: 2);
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("retrying"),
                    _ => new BranchState("retrying"),
                    branch => branch
                        .Then<RetryOnceStep>()
                        .WithRetry(2)
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("sibling"),
                    _ => new BranchState("sibling"),
                    branch => branch
                        .Then(_ =>
                        {
                            trace.Enqueue("sibling");
                            return ValueTask.CompletedTask;
                        })
                        .Return(state => state.Value.Name)))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "retry-fairness");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        trace.Should().Equal("retrying:1", "sibling", "retrying:2");
    }

    [Fact]
    public async Task SelectedParallel_WhenAllFailureStillRunsEveryAuthoredSibling()
    {
        var trace = new ConcurrentQueue<string>();
        using var provider = CreateProvider(
            services => services.AddSingleton(new FailingBranchStep(trace)));
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("failing"),
                    _ => new BranchState("failing"),
                    branch => branch
                        .Then<FailingBranchStep>()
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("sibling"),
                    _ => new BranchState("sibling"),
                    branch => branch
                        .Then(_ =>
                        {
                            trace.Enqueue("sibling");
                            return ValueTask.CompletedTask;
                        })
                        .Return(state => state.Value.Name)))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "wait-all-failure");
        var snapshot = await WaitForStatusAsync(
            instance,
            WorkflowInstanceStatus.Failed);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        trace.Should().Equal("failing", "sibling");
    }

    [Fact]
    public async Task SelectedParallel_WhenAllExceptionStillRunsEveryAuthoredSibling()
    {
        var trace = new ConcurrentQueue<string>();
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("throwing"),
                    _ => new BranchState("throwing"),
                    branch => branch
                        .Then(_ =>
                        {
                            trace.Enqueue("throwing");
                            return ValueTask.FromException(
                                new InvalidOperationException("branch exploded"));
                        })
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("sibling"),
                    _ => new BranchState("sibling"),
                    branch => branch
                        .Then(_ =>
                        {
                            trace.Enqueue("sibling");
                            return ValueTask.CompletedTask;
                        })
                        .Return(state => state.Value.Name)))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "wait-all-exception");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        trace.Should().Equal("throwing", "sibling");
    }

    [Fact]
    [Trait("Requirement", "CR-014a")]
    [Trait("AC", "AC-029")]
    public async Task SelectedParallel_WhenAllOutcomesMergesOrderedSuccessAndFailureData()
    {
        var trace = new ConcurrentQueue<string>();
        WorkflowFailure? observedFailure = null;
        using var provider = CreateProvider(
            services => services.AddSingleton(new FailingBranchStep(trace)));
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("failing"),
                    _ => new BranchState("failing"),
                    branch => branch
                        .Then<FailingBranchStep>()
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("succeeding"),
                    _ => new BranchState("succeeding"),
                    branch => branch.Return(state => state.Value.Name)))
            .WhenAllOutcomes((parent, outcomes) => parent.Value with
            {
                Results = outcomes.Select(outcome =>
                {
                    if (outcome is BranchOutcome<string>.Failed failed)
                    {
                        observedFailure = failed.Failure;
                    }

                    return outcome switch
                    {
                        BranchOutcome<string>.Succeeded success =>
                            $"{success.BranchId.Value}:success:{success.Result}",
                        BranchOutcome<string>.Failed failure =>
                            $"{failure.BranchId.Value}:failure:{failure.Failure.Code}",
                        _ => throw new InvalidOperationException("Unknown branch outcome.")
                    };
                }).ToList()
            })
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "ordered-outcomes");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        snapshot.Failure.Should().BeNull();
        state.Results.Should().Equal(
            "failing:failure:WF-LEGACY-LIFECYCLE",
            "succeeding:success:succeeding");
        observedFailure.Should().NotBeNull();
        observedFailure!.AuthoredLocation.Value.Should().Be(
            "workflow:$/n:00000001/parallel:00000000/n:00000000");
        observedFailure.Occurrence.Should().BeOfType<FailureOccurrence.Branch>()
            .Which.BranchId.Should().Be(AuthoredBranchId.Create("failing"));
    }

    [Fact]
    public async Task WideFixedParallel_CompletesWithoutACompilerOwnedFiberCeiling()
    {
        using var provider = CreateProvider(pathCeiling: 1);
        var root = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []));
        var definition = root.Parallel<int>(branches =>
        {
            foreach (var index in Enumerable.Range(0, 257))
            {
                var captured = index;
                branches.Branch<BranchState>(
                    AuthoredBranchId.Create($"branch-{index:D4}"),
                    _ => new BranchState($"branch-{index:D4}"),
                    branch => branch.Return(_ => captured));
            }
        })
        .WhenAll((parent, results) => parent.Value with
        {
            Results = [results.Count.ToString()]
        })
        .End()
        .Build();

        var instance = await StartAsync(provider, definition, "wide-parallel");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Results.Should().Equal("257");
    }

    [Fact]
    public async Task SelectedRoot_DelayedRetryBackgroundFailureFailsInstanceObservably()
    {
        var clock = new Clock(
            new DateTimeOffset(2026, 7, 30, 9, 0, 0, TimeSpan.Zero));
        var retry = new RetryOnceStep(new ConcurrentQueue<string>());
        using var provider = CreateProvider(
            services =>
            {
                services.AddSingleton<TimeProvider>(clock.TimeProvider);
                services.AddSingleton(retry);
            });
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Then<RetryOnceStep>()
            .WithRetry(2, TimeSpan.FromMilliseconds(10))
            .Then(_ => ValueTask.FromException(
                new InvalidOperationException("retry continuation exploded")))
            .End()
            .Build();
        var handle = Register(provider, definition);

        var start = handle.StartOrGetAsync(
            "delayed-retry",
            StartIdempotencyKey.Create("structured-delayed-retry"),
            TestContext.Current.CancellationToken).AsTask();
        await retry.FirstAttempt.Task.WaitAsync(TestContext.Current.CancellationToken);
        var instance = (await start).GetHandleOrThrow();
        (await instance.GetSnapshotAsync(TestContext.Current.CancellationToken))
            .Status.Should().Be(WorkflowInstanceStatus.Waiting);

        clock.Advance(TimeSpan.FromMilliseconds(10));
        var snapshot = await WaitForStatusAsync(
            instance,
            WorkflowInstanceStatus.Failed);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        snapshot.Failure!.Message.Should().Contain("retry continuation exploded");
    }

    [Fact]
    public async Task SelectedParallel_SaturatedPoolReleasesTurnForRunnableSiblingAndResumesOwner()
    {
        var pool = TransientPoolName.Create("structured-db");
        var trace = new ConcurrentQueue<string>();
        var holder = new AsyncGate();
        using var provider = CreateProvider(
            options: new EphemeralEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions
                {
                    MaxConcurrentExecutionPathsPerInstance = 2,
                    StepThrottles = []
                },
                TransientPools = [TransientPoolDefinition.Create(pool, 1)]
            });
        var holderDefinition = WaitingParallelDefinition(
            "pool-holder",
            AuthoredBranchId.Create("holder"),
            branch => branch
                .Then(async (_, cancellationToken) =>
                {
                    holder.Enter();
                    await holder.WaitForReleaseAsync(cancellationToken);
                })
                .WithTransientPool(pool)
                .Return(state => state.Value.Name));
        var targetDefinition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(WorkflowEventContract.Create(StartWork, EventContractVersion.Initial), _ => WaitCorrelation)
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("pooled"),
                    _ => new BranchState("pooled"),
                    branch => branch
                        .Then(_ =>
                        {
                            trace.Enqueue("pooled");
                            return ValueTask.CompletedTask;
                        })
                        .WithTransientPool(pool)
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("sibling"),
                    _ => new BranchState("sibling"),
                    branch => branch
                        .Then(_ =>
                        {
                            trace.Enqueue("sibling");
                            return ValueTask.CompletedTask;
                        })
                        .Return(state => state.Value.Name)))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();
        var holderInstance = await StartAsync(provider, holderDefinition, "pool-holder");
        var targetInstance = await StartAsync(provider, targetDefinition, "pool-target");

        var holderDelivery = DeliverAsync(
            provider,
            holderInstance,
            StartWork,
            WaitCorrelation,
            "pool-holder-start").AsTask();
        await holder.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.GetRequiredService<EphemeralWorkflowEngine>().GovernanceWaitStarting += () => parked.TrySetResult();
        var targetDelivery = DeliverAsync(
            provider,
            targetInstance,
            StartWork,
            WaitCorrelation,
            "pool-target-start").AsTask();
        await WaitForTraceCountAsync(trace, 1);

        trace.Should().Equal("sibling");
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        trace.Should().NotContain("pooled", "the pooled branch is parked until its physical slot is released");

        holder.Release();
        (await holderDelivery).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        (await targetDelivery).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        (await WaitForStatusAsync(targetInstance, WorkflowInstanceStatus.Completed))
            .Status.Should().Be(WorkflowInstanceStatus.Completed);
        trace.Should().Equal("sibling", "pooled");
    }

    [Fact]
    public async Task SelectedRoot_ResourceGrantBackgroundFailureFailsInstanceObservably()
    {
        var pool = TransientPoolName.Create("structured-failure-db");
        var holder = new AsyncGate();
        using var provider = CreateProvider(
            options: new EphemeralEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions
                {
                    MaxConcurrentExecutionPathsPerInstance = 2,
                    StepThrottles = []
                },
                TransientPools = [TransientPoolDefinition.Create(pool, 1)]
            });
        var holderDefinition = WaitingParallelDefinition(
            "failure-holder",
            AuthoredBranchId.Create("holder"),
            branch => branch
                .Then(async (_, cancellationToken) =>
                {
                    holder.Enter();
                    await holder.WaitForReleaseAsync(cancellationToken);
                })
                .WithTransientPool(pool)
                .Return(state => state.Value.Name));
        var targetDefinition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(WorkflowEventContract.Create(StartWork, EventContractVersion.Initial), _ => WaitCorrelation)
            .Then(_ => ValueTask.FromException(
                new InvalidOperationException("resource continuation exploded")))
            .WithTransientPool(pool)
            .End()
            .Build();
        var holderInstance = await StartAsync(provider, holderDefinition, "failure-holder");
        var targetInstance = await StartAsync(provider, targetDefinition, "failure-target");

        var holderDelivery = DeliverAsync(
            provider,
            holderInstance,
            StartWork,
            WaitCorrelation,
            "failure-holder-start").AsTask();
        await holder.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var targetDelivery = DeliverAsync(
            provider,
            targetInstance,
            StartWork,
            WaitCorrelation,
            "failure-target-start").AsTask();
        targetDelivery.IsCompleted.Should().BeFalse();

        holder.Release();
        _ = await holderDelivery;
        _ = await targetDelivery;
        var snapshot = await WaitForStatusAsync(
            targetInstance,
            WorkflowInstanceStatus.Failed);

        snapshot.Failure!.Message.Should().Contain("resource continuation exploded");
    }

    [Fact]
    public async Task SelectedParallel_ThrowingMergeFailsInstanceObservably()
    {
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches.Branch<BranchState>(
                AuthoredBranchId.Create("branch"),
                _ => new BranchState("result"),
                branch => branch.Return(state => state.Value.Name)))
            .WhenAll((_, _) => throw new InvalidOperationException("merge exploded"))
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "throwing-merge");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        snapshot.Failure!.Message.Should().Contain("merge exploded");
    }

    [Fact]
    public async Task SelectedParallel_ThrowingBranchReturnProjectorFailsInstanceObservably()
    {
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches.Branch<BranchState>(
                AuthoredBranchId.Create("branch"),
                _ => new BranchState("result"),
                branch => branch.Return(_ =>
                    throw new InvalidOperationException("branch projection exploded"))))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "throwing-projection");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        snapshot.Failure!.Message.Should().Contain("branch projection exploded");
    }

    [Fact]
    public async Task SelectedWait_ThrowingCorrelationSelectorAfterResumeFailsInstanceObservably()
    {
        var first = EventName.Create("structured-first");
        var second = EventName.Create("structured-second");
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(WorkflowEventContract.Create(first, EventContractVersion.Initial), _ => WaitCorrelation)
            .Wait(WorkflowEventContract.Create(second, EventContractVersion.Initial), _ => throw new InvalidOperationException("correlation exploded"))
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "throwing-correlation");

        var delivery = await DeliverAsync(
            provider,
            instance,
            first,
            WaitCorrelation,
            "throwing-correlation-first");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        delivery.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        snapshot.ActiveWaits.Should().BeEmpty();
        snapshot.Failure!.Message.Should().Contain("correlation exploded");
    }

    [Fact]
    public async Task SelectedStep_UserNotSupportedExceptionFailsThroughStepBoundary()
    {
        using var provider = CreateProvider(
            services => services.AddTransient<ThrowNotSupportedStep>());
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Then<ThrowNotSupportedStep>()
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "not-supported");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        snapshot.Failure!.Message.Should().Contain("user not supported");
    }

    [Fact]
    public async Task SelectedParallel_ExecutesIsolatedBranchesAndMergesInAuthoredOrder()
    {
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("first"),
                    _ => new BranchState("first"),
                    branch => branch
                        .Then(context =>
                        {
                            context.ReplaceState(new BranchState(
                                context.State.Name + "-isolated"));
                            return ValueTask.CompletedTask;
                        })
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("second"),
                    _ => new BranchState("second"),
                    branch => branch.Return(state => state.Value.Name)))
            .WhenAll((parent, results) => parent.Value with
            {
                Results = results.Select(result => result.Result).ToList()
            })
            .End(WorkflowOutcomeName.Create("merged"))
            .Build();

        var instance = await StartAsync(provider, definition, "isolated-order");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        snapshot.Outcome.Should().Be(WorkflowOutcomeName.Create("merged"));
        state.Results.Should().Equal("first-isolated", "second");
        state.Input.Should().Be("isolated-order");
    }

    [Fact]
    public async Task SelectedParallel_RemainsRunningWhileSiblingWaitsAndAnotherFiberExecutes()
    {
        var running = new AsyncGate();
        using var provider = CreateProvider(pathCeiling: 2);
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(WorkflowEventContract.Create(StartWork, EventContractVersion.Initial), _ => WaitCorrelation)
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("waiting"),
                    _ => new BranchState("waiting"),
                    branch => branch
                        .Wait(WorkflowEventContract.Create(Continue, EventContractVersion.Initial), _ => WaitCorrelation)
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("running"),
                    _ => new BranchState("running"),
                    branch => branch
                        .Then(async (_, cancellationToken) =>
                        {
                            running.Enter();
                            await running.WaitForReleaseAsync(cancellationToken);
                        })
                        .Return(state => state.Value.Name)))
            .WhenAll((parent, results) => parent.Value with
            {
                Results = results.Select(result => result.Result).ToList()
            })
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "running-and-waiting");

        var startFanout = DeliverAsync(
            provider,
            instance,
            StartWork,
            WaitCorrelation,
            "running-and-waiting-start").AsTask();
        await running.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var active = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        active.Status.Should().Be(WorkflowInstanceStatus.Running);
        active.ActiveWaits.Should().ContainSingle()
            .Which.EventContract!.EventName.Should().Be(Continue);

        running.Release();
        _ = await startFanout;
        var waiting = await WaitForStatusAsync(instance, WorkflowInstanceStatus.Waiting);
        waiting.ActiveWaits.Should().ContainSingle();

        var resume = await DeliverAsync(
            provider,
            instance,
            Continue,
            WaitCorrelation,
            "running-and-waiting-continue");
        resume.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        (await WaitForStatusAsync(instance, WorkflowInstanceStatus.Completed))
            .Status.Should().Be(WorkflowInstanceStatus.Completed);
    }

    [Fact]
    public async Task SelectedParallel_CeilingOneAdmitsAuthoredOrderWithDistinctWaits()
    {
        using var provider = CreateProvider(pathCeiling: 1);
        var secondCorrelation = CorrelationId.Create("structured-wait-second");
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(WorkflowEventContract.Create(StartWork, EventContractVersion.Initial), _ => WaitCorrelation)
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("first"),
                    _ => new BranchState("first"),
                    branch => branch
                        .Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial), _ => WaitCorrelation)
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("second"),
                    _ => new BranchState("second"),
                    branch => branch
                        .Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial), _ => secondCorrelation)
                        .Return(state => state.Value.Name)))
            .WhenAll((parent, results) => parent.Value with
            {
                Results = results.Select(result => result.Result).ToList()
            })
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "ceiling-one");
        _ = await DeliverAsync(
            provider,
            instance,
            StartWork,
            WaitCorrelation,
            "ceiling-one-start");
        var bothWaiting = await WaitForStatusAsync(instance, WorkflowInstanceStatus.Waiting);
        bothWaiting.ActiveWaits.Select(wait => wait.CorrelationId).Should().Equal(WaitCorrelation, secondCorrelation);
        var secondWait = bothWaiting.ActiveWaits[1];

        var first = await DeliverAsync(
            provider,
            instance,
            Ready,
            WaitCorrelation,
            "ceiling-one-first");
        var oneWaiting = await WaitForStatusAsync(instance, WorkflowInstanceStatus.Waiting);

        bothWaiting.ActiveWaits.Should().HaveCount(2);
        bothWaiting.ActiveWaits.Select(wait => wait.WaitId).Should().OnlyHaveUniqueItems();
        first.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        oneWaiting.ActiveWaits.Should().ContainSingle()
            .Which.WaitId.Should().Be(secondWait.WaitId);

        var second = await DeliverAsync(
            provider,
            instance,
            Ready,
            secondCorrelation,
            "ceiling-one-second");
        second.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        (await WaitForStatusAsync(instance, WorkflowInstanceStatus.Completed))
            .Status.Should().Be(WorkflowInstanceStatus.Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-107")]
    public async Task DuplicateWaitAfterAcceptance_FailsBeforeParkingTheSecondWait(bool dynamicWait)
    {
        using var provider = CreateProvider(
            services => services.AddSingleton<DuplicateReadyWaitStep>(),
            pathCeiling: 1);
        var ready = WorkflowEventContract.Create(Ready, EventContractVersion.Initial);
        var definition = Workflow.Ephemeral<ParentState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(WorkflowEventContract.Create(StartWork, EventContractVersion.Initial), _ => WaitCorrelation)
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("first"),
                    _ => new BranchState("first"),
                    branch => branch.Wait(ready, _ => WaitCorrelation).Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("second"),
                    _ => new BranchState("second"),
                    branch =>
                    {
                        if (dynamicWait)
                            branch.Then<DuplicateReadyWaitStep>().Return(state => state.Value.Name);
                        else
                            branch.Wait(ready, _ => WaitCorrelation).Return(state => state.Value.Name);
                    }))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "duplicate-after-acceptance");
        var token = TestContext.Current.CancellationToken;
        (await instance.GetSnapshotAsync(token)).ActiveWaits.Should().ContainSingle()
            .Which.EventContract!.EventName.Should().Be(StartWork);

        var delivered = await DeliverAsync(provider, instance, StartWork, WaitCorrelation, "duplicate-trigger");
        delivered.Status.Should().Be(EphemeralEventRouteStatus.Accepted);

        var rejected = await instance.GetSnapshotAsync(token);
        rejected.Status.Should().Be(WorkflowInstanceStatus.Failed);
        rejected.Failure!.Code.Should().Be("WF-WAIT-AMBIGUOUS");
        rejected.ActiveWaits.Should().BeEmpty();

        var events = new ProcessLocalEventRouter(provider);
        var released = await events.RouteByCorrelationAsync(
            definition.DefinitionId,
            ProcessLocalInboundEvent.Create(EventId.Create("duplicate-probe"), Ready, WaitCorrelation, DateTimeOffset.UtcNow),
            token);
        released.Status.Should().Be(ProcessLocalEventRouteStatus.NoActiveWait);
        released.InstanceId.Should().BeNull();
    }

    [Fact]
    public async Task ConsumedWait_AllowsTheSameKeyToRegisterAndRouteAgain()
    {
        using var provider = CreateProvider(pathCeiling: 1);
        var ready = WorkflowEventContract.Create(Ready, EventContractVersion.Initial);
        var definition = Workflow.Ephemeral<ParentState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(ready, _ => WaitCorrelation)
            .Wait(ready, _ => WaitCorrelation)
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "reuse-after-consumption");
        var token = TestContext.Current.CancellationToken;
        var first = (await instance.GetSnapshotAsync(token)).ActiveWaits.Should().ContainSingle().Which;
        var events = new ProcessLocalEventRouter(provider);

        (await Deliver("first-consumption")).Status.Should().Be(ProcessLocalEventRouteStatus.Accepted);
        var second = (await instance.GetSnapshotAsync(token)).ActiveWaits.Should().ContainSingle().Which;
        second.WaitId.Should().NotBe(first.WaitId);
        second.CorrelationId.Should().Be(first.CorrelationId);
        second.EventContract.Should().Be(first.EventContract);

        (await Deliver("second-consumption")).Status.Should().Be(ProcessLocalEventRouteStatus.Accepted);
        (await instance.GetSnapshotAsync(token)).Status.Should().Be(WorkflowInstanceStatus.Completed);
        (await Deliver("after-consumption")).Status.Should().Be(ProcessLocalEventRouteStatus.NoActiveWait);

        ValueTask<ProcessLocalEventRouteResult> Deliver(string eventId) =>
            events.RouteByCorrelationAsync(
                definition.DefinitionId,
                ProcessLocalInboundEvent.Create(EventId.Create(eventId), Ready, WaitCorrelation, DateTimeOffset.UtcNow),
                token);
    }

    private sealed class DuplicateReadyWaitStep : IStep<BranchState>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<BranchState> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent(WorkflowEventContract.Create(Ready, EventContractVersion.Initial), WaitCorrelation));
    }

    [Fact]
    public async Task SelectedStraightLineStep_ExecutesThroughCompiledPlan()
    {
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Then(context =>
            {
                context.State.Results.Add("step");
                return ValueTask.CompletedTask;
            })
            .End(WorkflowOutcomeName.Create("stepped"))
            .Build();

        var instance = await StartAsync(provider, definition, "straight-line");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        snapshot.Outcome.Should().Be(WorkflowOutcomeName.Create("stepped"));
        state.Results.Should().Equal("step");
    }

    [Fact]
    public async Task SelectedWait_ResumesOwningFiberAndProvidesEventToNextStep()
    {
        using var provider = CreateProvider(services =>
        {
            services.AddTransient<PortableWaitStep>();
            services.AddTransient<CapturePayloadStep>();
        });
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Then<PortableWaitStep>()
            .Then<CapturePayloadStep>()
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "portable-wait");
        var waiting = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        var delivery = await DeliverAsync(
            provider,
            instance,
            Continue,
            WaitCorrelation,
            "portable-wait-event",
            "portable-payload");
        var completed = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        waiting.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        waiting.ActiveWaits.Should().ContainSingle();
        delivery.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        completed.ActiveWaits.Should().BeEmpty();
        state.Results.Should().Equal("portable-payload");
    }

    [Fact]
    public async Task SelectedStructuralWait_ResumesOwningFiberAndProvidesEventToNextStep()
    {
        using var provider = CreateProvider(
            services => services.AddTransient<CapturePayloadStep>());
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(WorkflowEventContract<string>.Create(Continue, EventContractVersion.Initial), _ => WaitCorrelation)
            .Then<CapturePayloadStep>()
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "structural-wait");

        var delivery = await DeliverAsync(
            provider,
            instance,
            Continue,
            WaitCorrelation,
            "structural-wait-event",
            "structural-payload");
        var completed = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        delivery.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Results.Should().Equal("structural-payload");
    }

    [Fact]
    public async Task UnrecognizedReturnedResultRejectsTheStartAndReleasesTheParkedSiblingWait()
    {
        using var provider = CreateProvider(services => services.AddSingleton<ForeignResultStep>());
        var definition = Workflow.Ephemeral<ParentState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches
                .Branch<BranchState>(AuthoredBranchId.Create("parked"), _ => new BranchState("parked"),
                    branch => branch.Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial), _ => WaitCorrelation)
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(AuthoredBranchId.Create("invalid"), _ => new BranchState("invalid"),
                    branch => branch.Then<ForeignResultStep>().Return(state => state.Value.Name)))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();
        var token = TestContext.Current.CancellationToken;
        var handle = Register(provider, definition);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() =>
            handle.StartOrGetAsync("foreign", StartIdempotencyKey.Create("foreign"), token).AsTask());
        Assert.Contains(nameof(ForeignResult), error.Message);
        Assert.True(provider.GetRequiredService<ForeignResultStep>().ObservedParkedSibling);
        var engine = provider.GetRequiredService<EphemeralWorkflowEngine>();
        Assert.Null(engine.FindCorrelationTarget(definition.DefinitionId,
            WorkflowEventContract.Create(Ready, EventContractVersion.Initial), WaitCorrelation));
        var released = await new ProcessLocalEventRouter(provider).RouteByCorrelationAsync(definition.DefinitionId,
            ProcessLocalInboundEvent.Create(EventId.Create("post-rejection"), Ready, WaitCorrelation, DateTimeOffset.UtcNow), token);
        Assert.Equal(ProcessLocalEventRouteStatus.NoActiveWait, released.Status);
        Assert.Null(released.InstanceId);
    }

    // A consumer can derive a record through StepResult's synthesized protected copy constructor.
    private sealed record ForeignResult : StepResult
    {
        public ForeignResult() : base(new StepResult.Completed()) { }
    }

    private sealed class ForeignResultStep(EphemeralWorkflowEngine engine) : IStep<BranchState>
    {
        internal bool ObservedParkedSibling { get; private set; }

        public ValueTask<StepResult> ExecuteAsync(StepContext<BranchState> context, CancellationToken cancellationToken)
        {
            var id = context.Execution.WorkflowInstanceId;
            if (engine.TryGetFacadeInstance(id, out var instance))
            {
                var snapshot = instance!.ToSnapshot();
                ObservedParkedSibling = snapshot.ActiveWaits.Count == 1 && engine.FindCorrelationTarget(
                    snapshot.DefinitionId, WorkflowEventContract.Create(Ready, EventContractVersion.Initial), WaitCorrelation) == id;
            }
            return ValueTask.FromResult<StepResult>(new ForeignResult());
        }
    }

    [Fact]
    public async Task FailedBranchWaitsForItsParkedSiblingAndSkipsTheMergeAndContinuation()
    {
        var trace = new ConcurrentQueue<string>();
        using var provider = CreateProvider(services => services.AddSingleton(new FailingBranchStep(trace)));
        var definition = Workflow.Ephemeral<ParentState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches
                .Branch<BranchState>(AuthoredBranchId.Create("waiting"), _ => new BranchState("waiting"),
                    branch => branch.Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial), _ => WaitCorrelation)
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(AuthoredBranchId.Create("failing"), _ => new BranchState("failing"),
                    branch => branch.Then<FailingBranchStep>().Return(state => state.Value.Name)))
            .WhenAll((parent, _) => { trace.Enqueue("merged"); return parent.Value; })
            .Then(_ => { trace.Enqueue("continued"); return ValueTask.CompletedTask; })
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "wait-first");
        var token = TestContext.Current.CancellationToken;
        var waiting = await instance.GetSnapshotAsync(token);
        waiting.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        waiting.ActiveWaits.Should().ContainSingle().Which.CorrelationId.Should().Be(WaitCorrelation);
        trace.Should().Equal("failing");

        (await DeliverAsync(provider, instance, Ready, WaitCorrelation, "finish-wait")).Status
            .Should().Be(EphemeralEventRouteStatus.Accepted);
        var failed = await instance.GetSnapshotAsync(token);
        failed.Status.Should().Be(WorkflowInstanceStatus.Failed);
        failed.Failure!.Message.Should().Contain("branch failed");
        failed.ActiveWaits.Should().BeEmpty();
        trace.Should().Equal("failing");
    }

    [Fact]
    public async Task TypedInitFailureReturnsOneDiagnosticAndLeavesTheKeyAvailableForAnUnnamedTypedEnd()
    {
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(input => input < 0 ? throw new InvalidOperationException("negative input") : input + 2)
            .End(state => state.Value * 3)
            .Build();
        var handle = provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(definition).GetHandleOrThrow();
        var token = TestContext.Current.CancellationToken;
        var key = StartIdempotencyKey.Create("typed-init");

        var failure = await Assert.ThrowsAsync<WorkflowDefinitionException>(() => handle.StartOrGetAsync(-1, key, token).AsTask());
        var diagnostic = Assert.Single(failure.Diagnostics);
        Assert.Contains("Init", diagnostic.Message);
        Assert.Contains("negative input", diagnostic.Message);

        var accepted = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(
            await handle.StartOrGetAsync(4, key, token));
        Assert.False(accepted.WasExisting);
        var snapshot = await accepted.Handle.GetSnapshotAsync(token);
        Assert.Equal(WorkflowInstanceStatus.Completed, snapshot.Status);
        Assert.Null(snapshot.Outcome);
        Assert.Equal(18, await accepted.Handle.WaitForOutputAsync(token));
    }

    [Fact]
    public async Task LoopResumesAfterEmptyAndSkippedBranchesWithoutRepeatingTheirPredecessors()
    {
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(input => new ParentState(input, []))
            .While(state => state.Value.Input == "iterate" && state.Value.Results.Count < 2,
                body => body
                    .If(state => state.Value.Results.Count == 0, _ => { },
                        otherwise => otherwise.Then(context => Append(context, "else")))
                    .If(_ => false, then => then.Then(context => Append(context, "skipped")))
                    .Wait(WorkflowEventContract.Create(Continue, EventContractVersion.Initial), _ => WaitCorrelation)
                    .Then(context => Append(context, "resumed")))
            .Then(context => Append(context, "after"))
            .End()
            .Build();
        var handle = Register(provider, definition);
        var token = TestContext.Current.CancellationToken;
        async Task<WorkflowInstanceHandle> Start(string input) =>
            (await handle.StartOrGetAsync(input, StartIdempotencyKey.Create(input), token)).GetHandleOrThrow();

        var skipped = await Start("skip");
        (await skipped.GetSnapshotAsync(token)).Status.Should().Be(WorkflowInstanceStatus.Completed);
        (await skipped.GetStateAsync<ParentState>(token)).Results.Should().Equal("after");

        var running = await Start("iterate");
        (await running.GetSnapshotAsync(token)).Status.Should().Be(WorkflowInstanceStatus.Waiting);
        (await running.GetStateAsync<ParentState>(token)).Results.Should().BeEmpty();
        (await DeliverAsync(provider, running, Continue, WaitCorrelation, "first-iteration")).Status
            .Should().Be(EphemeralEventRouteStatus.Accepted);
        (await running.GetSnapshotAsync(token)).Status.Should().Be(WorkflowInstanceStatus.Waiting);
        (await running.GetStateAsync<ParentState>(token)).Results.Should().Equal("resumed", "else");
        (await DeliverAsync(provider, running, Continue, WaitCorrelation, "second-iteration")).Status
            .Should().Be(EphemeralEventRouteStatus.Accepted);
        (await running.GetSnapshotAsync(token)).Status.Should().Be(WorkflowInstanceStatus.Completed);
        (await running.GetStateAsync<ParentState>(token)).Results.Should().Equal("resumed", "else", "resumed", "after");

        static ValueTask Append(StepContext<ParentState> context, string value)
        {
            context.State.Results.Add(value);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task SelectedRootScopeWithNestedIf_UsesCompiledControlFlowContinuations()
    {
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .If(
                state => state.Value.Input == "run",
                then => then.Then(context =>
                {
                    context.State.Results.Add("conditional");
                    return ValueTask.CompletedTask;
                }))
            .Parallel<string>(branches => branches.Branch<BranchState>(
                AuthoredBranchId.Create("nested"),
                _ => new BranchState("nested"),
                branch => branch.Return(state => state.Value.Name)))
            .WhenAll((parent, results) => parent.Value with
            {
                Results = [.. parent.Value.Results, .. results.Select(result => result.Result)]
            })
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "run");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Results.Should().Equal("conditional", "nested");
    }

    [Fact]
    public async Task SelectedForEach_MaterializesIsolatedItemsAndMergesOutcomesByIndex()
    {
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .ForEach<string, ItemState, string>(
                parent => parent.Value.Input.Split(','),
                ForEachOptions.Create(3),
                item => new ItemState(item.Index, item.Item),
                body => body
                    .Then(context =>
                    {
                        context.ReplaceState(context.State with
                        {
                            Value = context.State.Value + "-item"
                        });
                        return ValueTask.CompletedTask;
                    })
                    .Return(state => state.Value.Value))
            .WhenAll((parent, results) => parent.Value with
            {
                Results = results.Select(result =>
                    $"{result.Index}:{result.Result}").ToList()
            })
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "alpha,beta,gamma");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Results.Should().Equal(
            "0:alpha-item",
            "1:beta-item",
            "2:gamma-item");
        state.Input.Should().Be("alpha,beta,gamma");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedForEach_EmptySnapshotMergesExactlyOnceUnderBothJoins(
        bool collectOutcomes)
    {
        var mergeCalls = 0;
        using var provider = CreateProvider();
        var root = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []));
        var join = root.ForEach<string, ItemState, string>(
            _ => [],
            ForEachOptions.Create(1),
            item => new ItemState(item.Index, item.Item),
            body => body.Return(state => state.Value.Value));
        var successor = collectOutcomes
            ? join.WhenAllOutcomes((parent, outcomes) =>
            {
                mergeCalls++;
                outcomes.Should().BeEmpty();
                return parent.Value with { Results = ["empty"] };
            })
            : join.WhenAll((parent, results) =>
            {
                mergeCalls++;
                results.Should().BeEmpty();
                return parent.Value with { Results = ["empty"] };
            });
        var definition = successor.End().Build();

        var instance = await StartAsync(
            provider,
            definition,
            collectOutcomes ? "empty-outcomes" : "empty-results");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        mergeCalls.Should().Be(1);
        state.Results.Should().Equal("empty");
    }

    [Fact]
    public async Task PublicForEach_MaxItemsRejectsBeforeAnyItemStateIsMaterialized()
    {
        var itemStateCalls = 0;
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .ForEach<string, ItemState, string>(
                _ => ["zero", "one"],
                ForEachOptions.Create(1),
                item =>
                {
                    Interlocked.Increment(ref itemStateCalls);
                    return new ItemState(item.Index, item.Item);
                },
                body => body.Return(state => state.Value.Value))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "max-items");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        snapshot.Failure!.Code.Should().Be("SFE-LIMIT-001");
        snapshot.Failure.Message.Should().Contain("exceeding MaxItems 1");
        itemStateCalls.Should().Be(0);
    }

    [Fact]
    public async Task PublicForEach_EncodedValueLimitRejectsBeforeAnyItemStateIsMaterialized()
    {
        var itemStateCalls = 0;
        var oversized = new string('x', 512 * 1024);
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .ForEach<string, ItemState, string>(
                _ => [oversized],
                ForEachOptions.Create(1),
                item =>
                {
                    Interlocked.Increment(ref itemStateCalls);
                    return new ItemState(item.Index, item.Item);
                },
                body => body.Return(state => state.Value.Value))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "encoded-limit");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Failed);
        snapshot.Failure!.Code.Should().Be("SFE-LIMIT-011");
        snapshot.Failure.Message.Should().Contain("exceeding");
        itemStateCalls.Should().Be(0);
    }

    [Fact]
    public async Task PublicForEach_TaggedFlatteningPreservesGroupIdentityAndFlatAggregationOrder()
    {
        TaggedWorkItem[] items =
        [
            new("group-a", "deploy", "unit-1"),
            new("group-a", "verify", "unit-1"),
            new("group-b", "deploy", "unit-2"),
            new("group-b", "verify", "unit-2")
        ];
        using var provider = CreateProvider();
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .ForEach<TaggedWorkItem, TaggedItemState, TaggedItemResult>(
                _ => items,
                ForEachOptions.Create(16, maxConcurrency: 2),
                item => new TaggedItemState(item.Index, item.Item, string.Empty),
                body => body
                    .If(
                        state => state.Value.Item.UnitKind == "deploy",
                        then => then.Then(context =>
                        {
                            context.State.Observation = "deployed";
                            return ValueTask.CompletedTask;
                        }),
                        otherwise => otherwise.Then(context =>
                        {
                            context.State.Observation = "verified";
                            return ValueTask.CompletedTask;
                        }))
                    .Return(state => new TaggedItemResult(
                        state.Value.Item.GroupId,
                        state.Value.Item.UnitKind,
                        state.Value.Item.UnitId,
                        state.Value.Observation)))
            .WhenAll((parent, results) => parent.Value with
            {
                Results = results.Select(result =>
                    $"{result.Index}:{result.Result.GroupId}:{result.Result.UnitKind}:" +
                    $"{result.Result.UnitId}:{result.Result.Observation}").ToList()
            })
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "tagged-items");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Results.Should().Equal(
            "0:group-a:deploy:unit-1:deployed",
            "1:group-a:verify:unit-1:verified",
            "2:group-b:deploy:unit-2:deployed",
            "3:group-b:verify:unit-2:verified");
    }

    [Fact]
    public async Task PublicParallel_WhenAllOutcomesCancellationSuppressesMergeAndClearsChildWaits()
    {
        var mergeCalls = 0;
        using var provider = CreateProvider(pathCeiling: 2);
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Parallel<string>(branches => branches
                .Branch<BranchState>(
                    AuthoredBranchId.Create("first"),
                    _ => new BranchState("first"),
                    branch => branch
                        .Wait(WorkflowEventContract.Create(Continue, EventContractVersion.Initial), _ => CorrelationId.Create("first"))
                        .Return(state => state.Value.Name))
                .Branch<BranchState>(
                    AuthoredBranchId.Create("second"),
                    _ => new BranchState("second"),
                    branch => branch
                        .Wait(WorkflowEventContract.Create(Continue, EventContractVersion.Initial), _ => CorrelationId.Create("second"))
                        .Return(state => state.Value.Name)))
            .WhenAllOutcomes((parent, _) =>
            {
                Interlocked.Increment(ref mergeCalls);
                return parent.Value with { Results = ["merged"] };
            })
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "cancel-fanout");
        var waiting = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        var cancellation = await instance.RequestCancellationAsync(
            TestContext.Current.CancellationToken);
        var cancelled = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        waiting.ActiveWaits.Should().HaveCount(2);
        cancellation.Should().Be(WorkflowCancellationRequestStatus.Requested);
        cancelled.Status.Should().Be(WorkflowInstanceStatus.Cancelled);
        cancelled.ActiveWaits.Should().BeEmpty();
        mergeCalls.Should().Be(0);
        state.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task PublicForEach_WhenAllTerminationSuppressesMergeAndClearsItemWaits()
    {
        var mergeCalls = 0;
        using var provider = CreateProvider(pathCeiling: 2);
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .ForEach<string, ItemState, string>(
                _ => ["zero", "one"],
                ForEachOptions.Create(2, 2),
                item => new ItemState(item.Index, item.Item),
                body => body
                    .Wait(WorkflowEventContract.Create(Continue, EventContractVersion.Initial), state => CorrelationId.Create(state.Value.Value))
                    .Return(state => state.Value.Value))
            .WhenAll((parent, _) =>
            {
                Interlocked.Increment(ref mergeCalls);
                return parent.Value with { Results = ["merged"] };
            })
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "terminate-fanout");
        var waiting = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        var termination = await instance.TerminateAsync(
            TestContext.Current.CancellationToken);
        var terminated = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        waiting.ActiveWaits.Should().HaveCount(2);
        termination.Should().Be(WorkflowTerminationStatus.Terminated);
        terminated.Status.Should().Be(WorkflowInstanceStatus.Terminated);
        terminated.ActiveWaits.Should().BeEmpty();
        mergeCalls.Should().Be(0);
        state.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task PublicParallel_ReferenceModelCompletionPermutationsProduceOneOrderedMerge()
    {
        foreach (var seed in new[] { 307, 311, 313 })
        {
            var mergeCalls = 0;
            using var provider = CreateProvider(pathCeiling: 4);
            var definition = Workflow.Ephemeral<ParentState>(
                    DefinitionId.New(),
                    DefinitionVersion.Initial)
                .Init<string>(value => new ParentState(value, []))
                .Parallel<string>(branches =>
                {
                    foreach (var index in Enumerable.Range(0, 4))
                    {
                        var captured = index;
                        branches.Branch<BranchState>(
                            AuthoredBranchId.Create($"branch-{captured}"),
                            _ => new BranchState(captured.ToString()),
                            branch => branch
                                .Wait(
                                    WorkflowEventContract.Create(Ready, EventContractVersion.Initial),
                                    _ => CorrelationId.Create($"branch-{captured}"))
                                .Return(state => state.Value.Name));
                    }
                })
                .WhenAll((parent, results) =>
                {
                    Interlocked.Increment(ref mergeCalls);
                    return parent.Value with
                    {
                        Results = results.Select(result => result.Result).ToList()
                    };
                })
                .End()
                .Build();
            var instance = await StartAsync(provider, definition, $"parallel-order-{seed}");

            foreach (var index in CompletionOrder(4, seed))
            {
                var result = await DeliverAsync(
                    provider,
                    instance,
                    Ready,
                    CorrelationId.Create($"branch-{index}"),
                    $"parallel-order-{seed}-{index}");
                result.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
            }

            var completed = await instance.GetSnapshotAsync(
                TestContext.Current.CancellationToken);
            var state = await instance.GetStateAsync<ParentState>(
                TestContext.Current.CancellationToken);
            completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
            completed.ActiveWaits.Should().BeEmpty();
            mergeCalls.Should().Be(1);
            state.Results.Should().Equal("0", "1", "2", "3");
        }
    }

    [Fact]
    public async Task PublicForEach_ReferenceModelCompletionPermutationsProduceOneIndexedMerge()
    {
        foreach (var seed in new[] { 401, 409, 419 })
        {
            var mergeCalls = 0;
            using var provider = CreateProvider(pathCeiling: 6);
            var definition = Workflow.Ephemeral<ParentState>(
                    DefinitionId.New(),
                    DefinitionVersion.Initial)
                .Init<string>(value => new ParentState(value, []))
                .ForEach<int, ItemState, string>(
                    _ => Enumerable.Range(0, 6).ToArray(),
                    ForEachOptions.Create(6, 6),
                    item => new ItemState(item.Index, item.Item.ToString()),
                    body => body
                        .Wait(
                            WorkflowEventContract.Create(Ready, EventContractVersion.Initial),
                            state => CorrelationId.Create($"item-{state.Value.Index}"))
                        .Return(state => state.Value.Value))
                .WhenAll((parent, results) =>
                {
                    Interlocked.Increment(ref mergeCalls);
                    return parent.Value with
                    {
                        Results = results.Select(result =>
                            $"{result.Index}:{result.Result}").ToList()
                    };
                })
                .End()
                .Build();
            var instance = await StartAsync(provider, definition, $"foreach-order-{seed}");

            foreach (var index in CompletionOrder(6, seed))
            {
                var result = await DeliverAsync(
                    provider,
                    instance,
                    Ready,
                    CorrelationId.Create($"item-{index}"),
                    $"foreach-order-{seed}-{index}");
                result.Status.Should().Be(EphemeralEventRouteStatus.Accepted);
            }

            var completed = await instance.GetSnapshotAsync(
                TestContext.Current.CancellationToken);
            var state = await instance.GetStateAsync<ParentState>(
                TestContext.Current.CancellationToken);
            completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
            completed.ActiveWaits.Should().BeEmpty();
            mergeCalls.Should().Be(1);
            state.Results.Should().Equal(
                "0:0",
                "1:1",
                "2:2",
                "3:3",
                "4:4",
                "5:5");
        }
    }

    [Fact]
    public async Task SelectedForEach_MaxConcurrencyLimitsAdmittedNonterminalFibers()
    {
        using var provider = CreateProvider(pathCeiling: 4);
        var definition = WaitingForEachDefinition(
            ForEachOptions.Create(3, 2),
            "alpha,beta,gamma");
        var instance = await StartAsync(provider, definition, "max-concurrency");
        var initial = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        initial.ActiveWaits.Select(wait => wait.CorrelationId!.Value)
            .Should().BeEquivalentTo("item-0", "item-1");
        _ = await DeliverAsync(
            provider,
            instance,
            Continue,
            CorrelationId.Create("item-0"),
            "max-concurrency-0");
        var admittedThird = await instance.GetSnapshotAsync(
            TestContext.Current.CancellationToken);
        admittedThird.ActiveWaits.Select(wait => wait.CorrelationId!.Value)
            .Should().BeEquivalentTo("item-1", "item-2");

        _ = await DeliverAsync(
            provider,
            instance,
            Continue,
            CorrelationId.Create("item-2"),
            "max-concurrency-2");
        _ = await DeliverAsync(
            provider,
            instance,
            Continue,
            CorrelationId.Create("item-1"),
            "max-concurrency-1");
        var completed = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Results.Should().Equal("alpha", "beta", "gamma");
    }

    [Fact]
    public async Task SelectedForEach_HostPathCeilingTightensNodeAdmissionAndParkedItemKeepsSlot()
    {
        using var provider = CreateProvider(pathCeiling: 1);
        var definition = WaitingForEachDefinition(
            ForEachOptions.Create(3, 3),
            "alpha,beta,gamma");
        var instance = await StartAsync(provider, definition, "host-ceiling");

        for (var index = 0; index < 3; index++)
        {
            var waiting = await instance.GetSnapshotAsync(
                TestContext.Current.CancellationToken);
            waiting.ActiveWaits.Should().ContainSingle()
                .Which.CorrelationId.Should().Be(
                    CorrelationId.Create($"item-{index}"));
            _ = await DeliverAsync(
                provider,
                instance,
                Continue,
                CorrelationId.Create($"item-{index}"),
                $"host-ceiling-{index}");
        }

        var completed = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);
        completed.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Results.Should().Equal("alpha", "beta", "gamma");
    }

    [Fact]
    public async Task SelectedForEach_ContinueWithPartialFailuresMergesEveryOutcome()
    {
        using var provider = CreateProvider(pathCeiling: 3);
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .ForEach<string, ItemState, string>(
                parent => parent.Value.Input.Split(','),
                ForEachOptions.Create(3, 3),
                item => new ItemState(item.Index, item.Item),
                body => body
                    .Then(context => context.State.Index == 1
                        ? ValueTask.FromException(
                            new WorkflowLifecycleException("item failed"))
                        : ValueTask.CompletedTask)
                    .Return(state => state.Value.Value))
            .WhenAllOutcomes((parent, outcomes) => parent.Value with
            {
                Results = outcomes.Select(outcome => outcome switch
                {
                    ForEachItemOutcome<string>.Succeeded success =>
                        $"{success.Index}:Succeeded:{success.Result}:",
                    ForEachItemOutcome<string>.Failed failure =>
                        $"{failure.Index}:Failed::{failure.Failure.Code}",
                    _ => throw new InvalidOperationException("Unknown item outcome.")
                }).ToList()
            })
            .End()
            .Build();

        var instance = await StartAsync(provider, definition, "alpha,beta,gamma");
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<ParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Results.Should().Equal(
            "0:Succeeded:alpha:",
            "1:Failed::WF-LEGACY-LIFECYCLE",
            "2:Succeeded:gamma:");
    }

    [Fact]
    public async Task SelectedForEach_WaitAllThenFailWaitsForEveryAdmittedItem()
    {
        using var provider = CreateProvider(pathCeiling: 3);
        var definition = Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .ForEach<string, ItemState, string>(
                parent => parent.Value.Input.Split(','),
                ForEachOptions.Create(3, 3),
                item => new ItemState(item.Index, item.Item),
                body => body
                    .If(
                        state => state.Value.Index == 1,
                        then => then.Then(_ => ValueTask.FromException(
                            new WorkflowLifecycleException("item failed"))),
                        otherwise => otherwise.Wait(
                            WorkflowEventContract.Create(Continue, EventContractVersion.Initial),
                            state => CorrelationId.Create(
                                $"item-{state.Value.Index}")))
                    .Return(state => state.Value.Value))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();
        var instance = await StartAsync(provider, definition, "alpha,beta,gamma");
        var waiting = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        waiting.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        waiting.ActiveWaits.Select(wait => wait.CorrelationId!.Value)
            .Should().BeEquivalentTo("item-0", "item-2");
        _ = await DeliverAsync(
            provider,
            instance,
            Continue,
            CorrelationId.Create("item-2"),
            "wait-all-2");
        (await instance.GetSnapshotAsync(TestContext.Current.CancellationToken))
            .Status.Should().Be(WorkflowInstanceStatus.Waiting);
        _ = await DeliverAsync(
            provider,
            instance,
            Continue,
            CorrelationId.Create("item-0"),
            "wait-all-0");
        var failed = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);

        failed.Status.Should().Be(WorkflowInstanceStatus.Failed);
        failed.ActiveWaits.Should().BeEmpty();
        failed.Failure!.Message.Should().Contain("item failed");
    }

    [Fact]
    public async Task SelectedForEach_ItemStateMaterializationBreaksParentAliases()
    {
        var input = new MutableParentState(
            [new MutableItem("a"), new MutableItem("b")],
            []);
        using var provider = CreateProvider(pathCeiling: 2);
        var definition = Workflow.Ephemeral<MutableParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<MutableParentState>(state => state)
            .ForEach<MutableItem, MutableItemState, string>(
                parent => parent.Value.Items,
                ForEachOptions.Create(2, 2),
                item => new MutableItemState(item.Index, item.Item),
                body => body
                    .Then(context =>
                    {
                        context.State.Item.Value += "-branch";
                        return ValueTask.CompletedTask;
                    })
                    .Return(state => state.Value.Item.Value))
            .WhenAll((parent, results) => parent.Value with
            {
                Results = results.Select(result => result.Result).ToList()
            })
            .End()
            .Build();
        var handle = provider.GetRequiredService<IWorkflowDefinitionRegistry>()
            .Register(definition)
            .GetHandleOrThrow();
        var instance = (await handle.StartOrGetAsync(
            input,
            StartIdempotencyKey.Create("structured-alias-isolation"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();
        var snapshot = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        var state = await instance.GetStateAsync<MutableParentState>(
            TestContext.Current.CancellationToken);

        snapshot.Status.Should().Be(WorkflowInstanceStatus.Completed);
        state.Items.Select(item => item.Value).Should().Equal("a", "b");
        state.Results.Should().Equal("a-branch", "b-branch");
        input.Items.Select(item => item.Value).Should().Equal("a", "b");
    }

    public static IEnumerable<object[]> JoinFailureSchedules =>
        from items in new[] { false, true }
        from outcomes in new[] { false, true }
        from order in new[] { "012", "021", "102", "120", "201", "210" }
        select new object[] { items, outcomes, order };

    [Theory]
    [MemberData(nameof(JoinFailureSchedules))]
    public async Task PublicJoins_AllMixedFailurePermutationsPreserveIndexedOutcomeAndWaitForLastChild(
        bool items, bool outcomes, string order)
    {
        var trace = new List<int>();
        var merges = 0;
        var continuations = 0;
        using var provider = CreateProvider(pathCeiling: 3);
        ValueTask Complete(int index)
        {
            trace.Add(index);
            return index == 1 ? ValueTask.CompletedTask
                : ValueTask.FromException(new InvalidOperationException($"failure-{index}"));
        }
        var root = Workflow.Ephemeral<ParentState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []));
        EphemeralWorkflowDefinition<string> definition;
        if (items)
        {
            var join = root.ForEach<int, ItemState, string>(_ => [0, 1, 2], ForEachOptions.Create(3, 3),
                item => new ItemState(item.Index, item.Item.ToString()),
                body => body.Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial),
                    state => CorrelationId.Create($"child-{state.Value.Index}"))
                    .Then(state => Complete(state.State.Index)).Return(state => state.Value.Value));
            definition = (outcomes
                ? join.WhenAllOutcomes((parent, values) =>
                {
                    merges++;
                    return parent.Value with { Results = values.Select(value => value switch
                    {
                        ForEachItemOutcome<string>.Succeeded s => $"{s.Index}:success:{s.Result}",
                        ForEachItemOutcome<string>.Failed f => $"{f.Index}:{f.Failure.Message}",
                        _ => throw new InvalidOperationException("Unexpected outcome")
                    }).ToList() };
                })
                : join.WhenAll((parent, _) => { merges++; return parent.Value; }))
                .Then(_ => { continuations++; return ValueTask.CompletedTask; }).End().Build();
        }
        else
        {
            var join = root.Parallel<string>(branches =>
            {
                for (var i = 0; i < 3; i++)
                {
                    var index = i;
                    branches.Branch<BranchState>(AuthoredBranchId.Create($"child-{index}"),
                        _ => new BranchState(index.ToString()),
                        body => body.Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial),
                            _ => CorrelationId.Create($"child-{index}"))
                            .Then(_ => Complete(index)).Return(state => state.Value.Name));
                }
            });
            definition = (outcomes
                ? join.WhenAllOutcomes((parent, values) =>
                {
                    merges++;
                    return parent.Value with { Results = values.Select(value => value switch
                    {
                        BranchOutcome<string>.Succeeded s => $"{s.BranchId.Value[^1]}:success:{s.Result}",
                        BranchOutcome<string>.Failed f => $"{f.BranchId.Value[^1]}:{f.Failure.Message}",
                        _ => throw new InvalidOperationException("Unexpected outcome")
                    }).ToList() };
                })
                : join.WhenAll((parent, _) => { merges++; return parent.Value; }))
                .Then(_ => { continuations++; return ValueTask.CompletedTask; }).End().Build();
        }
        var instance = await StartAsync(provider, definition, $"mixed-{items}-{outcomes}-{order}");
        for (var offset = 0; offset < order.Length; offset++)
        {
            var before = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
            before.Status.Should().Be(WorkflowInstanceStatus.Waiting);
            before.ActiveWaits.Should().HaveCount(3 - offset);
            merges.Should().Be(0);
            continuations.Should().Be(0);
            (await DeliverAsync(provider, instance, Ready, CorrelationId.Create($"child-{order[offset]}"),
                $"mixed-{offset}")).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        }
        var final = await instance.GetSnapshotAsync(TestContext.Current.CancellationToken);
        final.ActiveWaits.Should().BeEmpty();
        trace.Should().Equal(order.Select(value => value - '0'));
        if (outcomes)
        {
            final.Status.Should().Be(WorkflowInstanceStatus.Completed);
            merges.Should().Be(1);
            continuations.Should().Be(1);
            (await instance.GetStateAsync<ParentState>(TestContext.Current.CancellationToken))
                .Results.Should().Equal("0:failure-0", "1:success:1", "2:failure-2");
        }
        else
        {
            final.Status.Should().Be(WorkflowInstanceStatus.Failed);
            final.Failure!.Code.Should().Be("SFE-JOIN-FAILED");
            final.Failure.Causes.Select(cause => cause.Message).Should().Equal("failure-0", "failure-2");
            merges.Should().Be(0);
            continuations.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task PublicJoins_FinalChildAndTerminalCommandRespectTheRealLaneBoundary(
        bool items, bool terminate, bool completedFirst)
    {
        var gate = new FinalChildGate();
        var commandQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armCommand = false;
        var lane = new InstanceExecutionLane(onWorkItemEnqueued: _ =>
        {
            if (Volatile.Read(ref armCommand)) commandQueued.TrySetResult();
        });
        using var services = new ServiceCollection().AddSingleton(gate)
            .AddTransient<FinalChildGateStep<BranchState>>().AddTransient<FinalChildGateStep<ItemState>>()
            .BuildServiceProvider();
        using var engine = new EphemeralWorkflowEngine(TimeProvider.System,
            new EphemeralWorkflowEngineOptions { MaxConcurrentExecutionPathsPerInstance = 2 },
            new InMemoryInstanceRegistry(), lane, services);
        var registry = new EphemeralWorkflowDefinitionRegistry(engine);
        var router = new EphemeralWorkflowEventRouter(engine, registry);
        var merges = 0;
        var continuations = 0;
        var root = Workflow.Ephemeral<ParentState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []));
        EphemeralWorkflowDefinition<string> definition;
        if (items)
        {
            definition = root.ForEach<int, ItemState, string>(_ => [0, 1], ForEachOptions.Create(2, 2),
                    item => new ItemState(item.Index, item.Item.ToString()),
                    body => body.Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial),
                            state => CorrelationId.Create($"last-{state.Value.Index}"))
                        .If(state => state.Value.Index == 1, branch => branch.Then<FinalChildGateStep<ItemState>>())
                        .Return(state => state.Value.Value))
                .WhenAllOutcomes((parent, _) => { merges++; return parent.Value; })
                .Then(_ => { continuations++; return ValueTask.CompletedTask; }).End().Build();
        }
        else
        {
            definition = root.Parallel<string>(branches => branches
                    .Branch<BranchState>(AuthoredBranchId.Create("first"), _ => new BranchState("0"),
                        body => body.Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial),
                            _ => CorrelationId.Create("last-0")).Return(state => state.Value.Name))
                    .Branch<BranchState>(AuthoredBranchId.Create("last"), _ => new BranchState("1"),
                        body => body.Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial),
                                _ => CorrelationId.Create("last-1"))
                            .Then<FinalChildGateStep<BranchState>>().Return(state => state.Value.Name)))
                .WhenAllOutcomes((parent, _) => { merges++; return parent.Value; })
                .Then(_ => { continuations++; return ValueTask.CompletedTask; }).End().Build();
        }
        var token = TestContext.Current.CancellationToken;
        var guard = TimeSpan.FromSeconds(10);
        var instance = (await registry.Register(definition).GetHandleOrThrow().StartOrGetAsync("lane",
            StartIdempotencyKey.Create("e05-lane"), token)).GetHandleOrThrow();
        Task<EphemeralEventRouteResult> Route(int index) => router.RouteToInstanceAsync(instance.InstanceId,
            EphemeralTestEvent.Create(EventId.Create($"last-{index}"), Ready,
                CorrelationId.Create($"last-{index}"), DateTimeOffset.UtcNow), token).AsTask();
        await Route(0);
        var last = Route(1);
        var lastOutcome = Record.ExceptionAsync(async () => await last).AsTask();
        Task? command = null;
        try
        {
            await gate.Entered.Task.WaitAsync(guard, token);
            if (completedFirst)
            {
                gate.Release.TrySetResult();
                (await last.WaitAsync(guard, token)).Status.Should().Be(EphemeralEventRouteStatus.Accepted);
                (await instance.GetSnapshotAsync(token)).Status.Should().Be(WorkflowInstanceStatus.Completed);
                if (terminate) (await instance.TerminateAsync(token)).Should().Be(WorkflowTerminationStatus.AlreadyTerminal);
                else (await instance.RequestCancellationAsync(token)).Should().Be(WorkflowCancellationRequestStatus.AlreadyTerminal);
            }
            else
            {
                Volatile.Write(ref armCommand, true);
                command = terminate ? instance.TerminateAsync(token).AsTask() : instance.RequestCancellationAsync(token).AsTask();
                await gate.Cancelled.Task.WaitAsync(guard, token);
                await commandQueued.Task.WaitAsync(guard, token);
                merges.Should().Be(0);
                continuations.Should().Be(0);
                gate.Release.TrySetResult();
                await command.WaitAsync(guard, token);
                var error = (await lastOutcome.WaitAsync(guard, token)).Should()
                    .BeAssignableTo<OperationCanceledException>().Which;
                error.CancellationToken.Should().NotBe(token);
                error.CancellationToken.IsCancellationRequested.Should().BeTrue();
            }
            var snapshot = await instance.GetSnapshotAsync(token);
            snapshot.Status.Should().Be(completedFirst ? WorkflowInstanceStatus.Completed
                : terminate ? WorkflowInstanceStatus.Terminated : WorkflowInstanceStatus.Cancelled);
            snapshot.ActiveWaits.Should().BeEmpty();
            merges.Should().Be(completedFirst ? 1 : 0);
            continuations.Should().Be(completedFirst ? 1 : 0);
            await instance.WaitForSettlementAsync(token).AsTask().WaitAsync(guard, token);
        }
        finally
        {
            gate.Release.TrySetResult();
#pragma warning disable xUnit1051 // Drain real admitted work even when the test token is cancelled.
            try { await lastOutcome.WaitAsync(guard); }
            finally
            {
                try { if (command is not null) await command.WaitAsync(guard); }
                finally
                {
                    (await engine.HostLifetime.StopAsync(Timeout.InfiniteTimeSpan, CancellationToken.None)
                        .AsTask().WaitAsync(guard)).Should().BeOfType<EphemeralHostShutdownResult.Completed>();
                }
            }
#pragma warning restore xUnit1051
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicForEach_OrdinaryFailureRefillsItsSlotWhileAnotherItemRemainsParked(bool outcomes)
    {
        using var provider = CreateProvider(pathCeiling: 2);
        var merges = 0;
        var continuations = 0;
        var join = Workflow.Ephemeral<ParentState>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .ForEach<int, ItemState, string>(_ => [0, 1, 2], ForEachOptions.Create(3, 2),
                item => new ItemState(item.Index, item.Item.ToString()),
                body => body.If(state => state.Value.Index == 1,
                        failed => failed.Then(_ => ValueTask.FromException(new IOException("failed-item-1"))),
                        waiting => waiting.Wait(WorkflowEventContract.Create(Ready, EventContractVersion.Initial),
                            state => CorrelationId.Create($"refill-{state.Value.Index}")))
                    .Return(state => state.Value.Value));
        var definition = (outcomes
            ? join.WhenAllOutcomes((parent, values) =>
            {
                merges++;
                return parent.Value with { Results = values.Select(value => value switch
                {
                    ForEachItemOutcome<string>.Succeeded s => $"{s.Index}:success:{s.Result}",
                    ForEachItemOutcome<string>.Failed f => $"{f.Index}:{f.Failure.Message}",
                    _ => throw new InvalidOperationException("Unexpected outcome")
                }).ToList() };
            })
            : join.WhenAll((parent, _) => { merges++; return parent.Value; }))
            .Then(_ => { continuations++; return ValueTask.CompletedTask; }).End().Build();
        var token = TestContext.Current.CancellationToken;
        var instance = await StartAsync(provider, definition, $"refill-{outcomes}");
        var waiting = await instance.GetSnapshotAsync(token);
        waiting.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        waiting.ActiveWaits.Select(wait => wait.CorrelationId!.Value).Should().BeEquivalentTo("refill-0", "refill-2");
        merges.Should().Be(0);
        continuations.Should().Be(0);
        (await DeliverAsync(provider, instance, Ready, CorrelationId.Create("refill-2"), "refill-second"))
            .Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        waiting = await instance.GetSnapshotAsync(token);
        waiting.Status.Should().Be(WorkflowInstanceStatus.Waiting);
        waiting.ActiveWaits.Should().ContainSingle().Which.CorrelationId!.Value.Should().Be("refill-0");
        merges.Should().Be(0);
        continuations.Should().Be(0);
        (await DeliverAsync(provider, instance, Ready, CorrelationId.Create("refill-0"), "refill-last"))
            .Status.Should().Be(EphemeralEventRouteStatus.Accepted);
        var final = await instance.GetSnapshotAsync(token);
        final.ActiveWaits.Should().BeEmpty();
        final.Status.Should().Be(outcomes ? WorkflowInstanceStatus.Completed : WorkflowInstanceStatus.Failed);
        merges.Should().Be(outcomes ? 1 : 0);
        continuations.Should().Be(outcomes ? 1 : 0);
        if (outcomes)
            (await instance.GetStateAsync<ParentState>(token)).Results.Should()
                .Equal("0:success:0", "1:failed-item-1", "2:success:2");
        else final.Failure!.Message.Should().Be("failed-item-1");
        await instance.WaitForSettlementAsync(token);
    }

    private sealed class FinalChildGate
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FinalChildGateStep<T>(FinalChildGate gate) : IStep<T>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<T> context, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => gate.Cancelled.TrySetResult());
            gate.Entered.TrySetResult();
            await gate.Release.Task;
            return new StepResult.Completed();
        }
    }

    private static ServiceProvider CreateProvider(
        Action<ServiceCollection>? configure = null,
        int pathCeiling = 4,
        EphemeralEngineHostOptions? options = null)
    {
        var services = new ServiceCollection();
        configure?.Invoke(services);
        services.AddOrcaCoreEphemeralEngine(options ?? new EphemeralEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions
            {
                MaxConcurrentExecutionPathsPerInstance = pathCeiling,
                StepThrottles = []
            },
            TransientPools = []
        });
        return services.BuildServiceProvider();
    }

    private static EphemeralDefinitionHandle<string> Register(
        ServiceProvider provider,
        EphemeralWorkflowDefinition<string> definition) =>
        provider.GetRequiredService<IWorkflowDefinitionRegistry>()
            .Register(definition)
            .GetHandleOrThrow();

    private static async Task<WorkflowInstanceHandle> StartAsync(
        ServiceProvider provider,
        EphemeralWorkflowDefinition<string> definition,
        string input) =>
        (await Register(provider, definition).StartOrGetAsync(
            input,
            StartIdempotencyKey.Create($"structured-{input}"),
            TestContext.Current.CancellationToken)).GetHandleOrThrow();

    private static ValueTask<EphemeralEventRouteResult> DeliverAsync(
        ServiceProvider provider,
        WorkflowInstanceHandle instance,
        EventName eventName,
        CorrelationId correlation,
        string eventId) =>
        provider.GetRequiredService<EphemeralWorkflowEventRouter>()
            .RouteToInstanceAsync(
                instance.InstanceId,
                EphemeralTestEvent.Create(
                    EventId.Create(eventId),
                    eventName,
                    correlation,
                    DateTimeOffset.UtcNow),
                TestContext.Current.CancellationToken);

    private static ValueTask<EphemeralEventRouteResult> DeliverAsync<TPayload>(
        ServiceProvider provider,
        WorkflowInstanceHandle instance,
        EventName eventName,
        CorrelationId correlation,
        string eventId,
        TPayload payload) =>
        provider.GetRequiredService<EphemeralWorkflowEventRouter>()
            .RouteToInstanceAsync(
                instance.InstanceId,
                EphemeralTestEvent<TPayload>.Create(
                    EventId.Create(eventId),
                    eventName,
                    correlation,
                    payload,
                    DateTimeOffset.UtcNow),
                TestContext.Current.CancellationToken);

    private static async Task<WorkflowInstanceSnapshot> WaitForStatusAsync(
        WorkflowInstanceHandle instance,
        WorkflowInstanceStatus status)
    {
        while (true)
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            var snapshot = await instance.GetSnapshotAsync(
                TestContext.Current.CancellationToken);
            if (snapshot.Status == status)
            {
                return snapshot;
            }

            await Task.Yield();
        }
    }

    private static async Task WaitForTraceCountAsync(
        ConcurrentQueue<string> trace,
        int count)
    {
        while (trace.Count < count)
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    private static EphemeralWorkflowDefinition<string> WaitingParallelDefinition(
        string name,
        AuthoredBranchId branchId,
        Action<EphemeralBranchBuilder<BranchState, string>> body) =>
        Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(value => new ParentState(value, []))
            .Wait(WorkflowEventContract.Create(StartWork, EventContractVersion.Initial), _ => WaitCorrelation)
            .Parallel<string>(branches => branches.Branch(
                branchId,
                _ => new BranchState(name),
                body))
            .WhenAll((parent, _) => parent.Value)
            .End()
            .Build();

    private static EphemeralWorkflowDefinition<string> WaitingForEachDefinition(
        ForEachOptions options,
        string items) =>
        Workflow.Ephemeral<ParentState>(
                DefinitionId.New(),
                DefinitionVersion.Initial)
            .Init<string>(_ => new ParentState(items, []))
            .ForEach<string, ItemState, string>(
                parent => parent.Value.Input.Split(','),
                options,
                item => new ItemState(item.Index, item.Item),
                body => body
                    .Wait(
                        WorkflowEventContract.Create(Continue, EventContractVersion.Initial),
                        state => CorrelationId.Create(
                            $"item-{state.Value.Index}"))
                    .Return(state => state.Value.Value))
            .WhenAll((parent, results) => parent.Value with
            {
                Results = results.Select(result => result.Result).ToList()
            })
            .End()
            .Build();

    private static int[] CompletionOrder(int count, int seed)
    {
        var result = Enumerable.Range(0, count).ToArray();
        var random = new Random(seed);
        for (var index = result.Length - 1; index > 0; index--)
        {
            var swap = random.Next(index + 1);
            (result[index], result[swap]) = (result[swap], result[index]);
        }

        return result;
    }

    private sealed record ParentState(string Input, List<string> Results);

    private sealed record BranchState(string Name);

    private sealed record ItemState(int Index, string Value);

    private sealed record TaggedWorkItem(
        string GroupId,
        string UnitKind,
        string UnitId);

    private sealed class TaggedItemState(
        int index,
        TaggedWorkItem item,
        string observation)
    {
        public int Index { get; } = index;

        public TaggedWorkItem Item { get; } = item;

        public string Observation { get; set; } = observation;
    }

    private sealed record TaggedItemResult(
        string GroupId,
        string UnitKind,
        string UnitId,
        string Observation);

    private sealed record MutableParentState(
        List<MutableItem> Items,
        List<string> Results);

    private sealed class MutableItem(string value)
    {
        public string Value { get; set; } = value;
    }

    private sealed record MutableItemState(int Index, MutableItem Item);

    private sealed class RetryOnceStep(ConcurrentQueue<string> trace) : IStep<BranchState>, IStep<ParentState>
    {
        private int attempts;

        internal TaskCompletionSource FirstAttempt { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<StepResult> ExecuteAsync(
            StepContext<BranchState> context,
            CancellationToken cancellationToken) =>
            ExecuteCore();

        ValueTask<StepResult> IStep<ParentState>.ExecuteAsync(
            StepContext<ParentState> context,
            CancellationToken cancellationToken) =>
            ExecuteCore();

        private ValueTask<StepResult> ExecuteCore()
        {
            var attempt = Interlocked.Increment(ref attempts);
            trace.Enqueue($"retrying:{attempt}");
            if (attempt == 1)
            {
                FirstAttempt.TrySetResult();
                return ValueTask.FromResult<StepResult>(
                    new StepResult.Failed(
                        new WorkflowLifecycleException("retry once")));
            }

            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class FailingBranchStep(ConcurrentQueue<string> trace) : IStep<BranchState>
    {
        public ValueTask<StepResult> ExecuteAsync(
            StepContext<BranchState> context,
            CancellationToken cancellationToken)
        {
            trace.Enqueue(context.State.Name);
            return ValueTask.FromResult<StepResult>(
                new StepResult.Failed(
                    new WorkflowLifecycleException("branch failed")));
        }
    }

    private sealed class ThrowNotSupportedStep : IStep<ParentState>
    {
        public ValueTask<StepResult> ExecuteAsync(
            StepContext<ParentState> context,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("user not supported");
    }

    private sealed class PortableWaitStep : IStep<ParentState>
    {
        public ValueTask<StepResult> ExecuteAsync(
            StepContext<ParentState> context,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(
                new StepResult.WaitForEvent<string>(
                    WorkflowEventContract<string>.Create(Continue, EventContractVersion.Initial),
                    WaitCorrelation));
    }

    private sealed class CapturePayloadStep : IStep<ParentState>
    {
        public ValueTask<StepResult> ExecuteAsync(
            StepContext<ParentState> context,
            CancellationToken cancellationToken)
        {
            context.State.Results.Add(
                context.ResumedEvent is null
                    ? "unexpected:null"
                    : context.ResumedEvent.GetPayload(WorkflowEventContract<string>.Create(
                        context.ResumedEvent.EventContract.EventName,
                        context.ResumedEvent.EventContract.Version)));
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class AsyncGate
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TaskCompletionSource Released { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Enter() => Entered.TrySetResult();

        internal Task WaitForReleaseAsync(CancellationToken cancellationToken) =>
            Released.Task.WaitAsync(cancellationToken);

        internal void Release() => Released.TrySetResult();
    }
}
