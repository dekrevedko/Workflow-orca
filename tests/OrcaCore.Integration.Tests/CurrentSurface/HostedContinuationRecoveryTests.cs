using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class HostedContinuationRecoveryTests
{
    private static readonly WorkflowEventContract Gate =
        WorkflowEventContract.Create(EventName.Create("resume"), EventContractVersion.Initial);

    private static CorrelationId Key(int n) => CorrelationId.Create($"case-{n}");

    private sealed class Declined() : OrcaCoreException("DECLINED", "Rejected by sibling");

    private sealed class Increment : IStep<int>
    {
        public ConcurrentQueue<int> Inputs { get; } = new();

        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Inputs.Enqueue(context.State);
            if (context.State < 0) return ValueTask.FromResult<StepResult>(new StepResult.Failed(new Declined()));
            context.ReplaceState(context.State + 1);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    [Fact]
    [Trait("AC", "DR-AC-010")]
    public async Task TwoHostsSharingOneStore_CommitEachOfOneHundredContinuationsOnce()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Wait(Gate, s => Key(s.Value)).Then<Increment>().End(s => s.Value).Build();
        using var stores = DurableTestHosts.CreateSharedInMemoryStores();
        using var first = Worker(stores, flow);
        using var second = Worker(stores, flow);
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var workers = new[] { first, second };
        var instances = await Task.WhenAll(Enumerable.Range(0, 100).Select(async n =>
            (await Handle(workers[n % 2], flow).StartOrGetAsync(n, StartIdempotencyKey.Create($"start-{n}"), ct))
                .GetHandleOrThrow()));
        Assert.Equal(100, instances.Select(x => x.InstanceId).Distinct().Count());

        var send = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completions = instances.Select(async (instance, n) =>
        {
            var id = instance.InstanceId;
            var peer = workers[1 - n % 2];
            await send.Task.WaitAsync(ct);
            await Resume(peer, id, n, ct);
            Assert.Equal(n + 1, await instance.WaitForOutputAsync(ct));
            var facts = await stores.EventStore.LoadTailAsync(new(id), StreamVersion.Empty, ct);
            Assert.Single(facts.OfType<WorkflowWaitMatchedEvent>());
            Assert.Single(facts.OfType<WorkflowStepCompletedEvent>());
            Assert.Single(facts.OfType<WorkflowCompletedEvent>());
        }).ToArray();
        send.SetResult();
        await Task.WhenAll(completions);
        await first.StopAsync(ct);
        await second.StopAsync(ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "DR-AC-006")]
    [Trait("AC", "DR-AC-032")]
    public Task Restart_ResumesOnlyTheNestedConditionalThatOwnsTheWait(bool holdStart) =>
        RecoverJoinAsync(outcomes: false, failSibling: false, cancel: false, holdStart: holdStart);

    [Fact]
    [Trait("AC", "DR-AC-032")]
    [Trait("AC", "AC-205")]
    public Task Restart_WhenAllWaitsForTheHealthySiblingBeforeFailingWithoutMerge() =>
        RecoverJoinAsync(outcomes: false, failSibling: true, cancel: false);

    [Fact]
    [Trait("AC", "DR-AC-032")]
    [Trait("AC", "AC-204")]
    [Trait("AC", "AC-205")]
    public Task Restart_WhenAllOutcomesMergesInAuthoredOrderThenBranchesOnTheSummary() =>
        RecoverJoinAsync(outcomes: true, failSibling: true, cancel: false);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [Trait("AC", "DR-AC-032")]
    [Trait("AC", "AC-205")]
    public Task Restart_ParentCancellationSuppressesBothMerges(bool outcomes, bool competingOwner) =>
        RecoverJoinAsync(outcomes, failSibling: false, cancel: true, competingOwner);

    private static async Task RecoverJoinAsync(bool outcomes, bool failSibling, bool cancel,
        bool competingOwner = false, bool holdStart = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var slow = AuthoredBranchId.Create("slow");
        var fast = AuthoredBranchId.Create("fast");
        var merges = 0;
        var branches = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n)
            .Parallel<int>(p => p
                .Branch<int>(slow, _ => 10, b => b.If(s => s.Value == 10,
                    yes => yes.Wait(Gate, _ => Key(10)).Then<Increment>()).Return(s => s.Value))
                .Branch<int>(fast, _ => failSibling ? -1 : 20, b => b.Then<Increment>().Return(s => s.Value)));
        var flow = (outcomes
            ? branches.WhenAllOutcomes((_, results) =>
            {
                Interlocked.Increment(ref merges);
                Assert.Equal(new[] { slow, fast }, results.Select(r => r.BranchId));
                Assert.Equal("DECLINED", Assert.IsType<BranchOutcome<int>.Failed>(results[1]).Failure.Code);
                return Assert.IsType<BranchOutcome<int>.Succeeded>(results[0]).Result;
            })
            : branches.WhenAll((_, results) =>
            {
                Interlocked.Increment(ref merges);
                Assert.Equal(new[] { slow, fast }, results.Select(r => r.BranchId));
                return results[0].Result * 100 + results[1].Result;
            }))
            .If(s => s.Value == 11, yes => yes.Then<Increment>())
            .End(s => s.Value).Build();

        using var stores = DurableTestHosts.CreateSharedInMemoryStores();
        var startOwner = holdStart ? new StorageReservationProbe.StartHandoff() : null;
        using var first = Worker(stores, flow, startOwner);
        await first.StartAsync(ct);
        var started = (await Handle(first, flow).StartOrGetAsync(0, StartIdempotencyKey.Create("join"), ct))
            .GetHandleOrThrow();
        var id = started.InstanceId;
        async Task<bool> JoinReadyAsync()
        {
            // Start commits before the first owner drives the branches.
            var checkpoint = await stores.EventStore.LoadCheckpointAsync(id, ct);
            if (!checkpoint.HasValue) return false;
            var fibers = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload).Fibers;
            return fibers.Any(f => f.Blocked?.Reason == DurableFiberBlockedReason.Wait) &&
                   fibers.Any(f => f.Phase == (failSibling ? DurableFiberPhase.Failed : DurableFiberPhase.Completed));
        }

        if (startOwner is not null)
        {
            try
            {
                Assert.False((await stores.EventStore.LoadCheckpointAsync(id, ct)).HasValue);
                Assert.False(await JoinReadyAsync());
            }
            finally { await startOwner.ReleaseAsync(id, first.Services, ct); }
        }
        while (!await JoinReadyAsync())
        {
            Assert.Null((await started.GetSnapshotAsync(ct)).CompletedAt);
            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, ct);
        }
        var wait = Assert.Single((await started.GetSnapshotAsync(ct)).ActiveWaits);
        Assert.Equal(failSibling ? -1 : 20, Assert.Single(first.Services.GetRequiredService<Increment>().Inputs));
        Assert.Equal(0, merges);
        await first.StopAsync(ct);

        var peer = competingOwner ? new StorageReservationProbe.CancellationHandoff(id) : null;
        using var replacement = Worker(stores, flow, peer);
        await replacement.StartAsync(ct);
        var restored = await Handle(replacement, flow).GetInstanceAsync(id, ct);
        Assert.Equal(wait.WaitId, Assert.Single((await restored.GetSnapshotAsync(ct)).ActiveWaits).WaitId);
        if (cancel)
        {
            Assert.Equal(WorkflowCancellationRequestStatus.Requested, await restored.RequestCancellationAsync(ct));
            // The request can be committed while another owner still blocks finalization.
            var terminal = restored.WaitForTerminalAsync(ct);
            if (peer is not null)
            {
                Assert.Equal(WorkflowInstanceStatus.CancellationRequested, (await restored.GetSnapshotAsync(ct)).Status);
                Assert.False(terminal.IsCompleted);
                Assert.Equal(0, merges);
                Assert.Empty(replacement.Services.GetRequiredService<Increment>().Inputs);
                await peer.ReleaseAsync(replacement.Services, ct);
            }
            Assert.Equal(WorkflowInstanceStatus.Cancelled, (await terminal).Status);
            Assert.Equal(WorkflowInstanceStatus.Cancelled, (await restored.GetSnapshotAsync(ct)).Status);
        }
        else
        {
            await Resume(replacement, id, 10, ct);
            if (failSibling && !outcomes)
            {
                var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(
                    async () => await restored.WaitForOutputAsync(ct));
                Assert.Equal("DECLINED", error.Failure?.Code);
            }
            else Assert.Equal(outcomes ? 12 : 1121, await restored.WaitForOutputAsync(ct));
        }

        Assert.Equal(cancel || (failSibling && !outcomes) ? 0 : 1, merges);
        var facts = await stores.EventStore.LoadTailAsync(new(id), StreamVersion.Empty, ct);
        Assert.Single(facts.OfType<WorkflowWaitRegisteredEvent>());
        if (cancel)
        {
            Assert.Single(facts.OfType<WorkflowCancellationRequestedEvent>());
            Assert.Equal(WorkflowInstanceStatus.Cancelled, Assert.Single(facts.OfType<WorkflowTerminalEvent>()).Status);
            Assert.Empty(facts.OfType<WorkflowWaitMatchedEvent>());
        }
        else Assert.Equal(wait.WaitId, Assert.Single(facts.OfType<WorkflowWaitMatchedEvent>()).WaitId);
        var resumed = replacement.Services.GetRequiredService<Increment>().Inputs;
        if (cancel) Assert.Empty(resumed);
        else if (outcomes) Assert.Equal(new[] { 10, 11 }, resumed);
        else Assert.Equal(10, Assert.Single(resumed));
        Assert.Distinct(facts.OfType<WorkflowStepCompletedEvent>().Select(e => e.StepPath));
        await replacement.StopAsync(ct);
    }

    private static async Task Resume(IHost host, InstanceId id, int n, CancellationToken ct)
    {
        var message = WorkflowInboundEvent.Create(Gate, EventId.Create($"event-{n}"), Key(n), null,
            DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(id));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
            await host.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, ct));
    }

    private static IHost Worker(
        DurableTestHosts.SharedInMemoryDurableStores stores, DurableWorkflowDefinition<int, int> flow,
        StorageReservationProbe.ActivationHandoff? handoff = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(stores.EventStore.GetType(), stores.EventStore)
            .AddSingleton(stores.ResourceGovernanceStore.GetType(), stores.ResourceGovernanceStore)
            .AddSingleton(stores.ResourcePoolStore.GetType(), stores.ResourcePoolStore);
        builder.Services.AddOrcaCoreEventReader(Gate);
        builder.Services.AddSingleton<Increment>();
        builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(flow);
        handoff?.Register(builder.Services);
        return builder.Build();
    }

    private static DurableDefinitionHandle<int, int> Handle(IHost host, DurableWorkflowDefinition<int, int> flow) =>
        host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
}
