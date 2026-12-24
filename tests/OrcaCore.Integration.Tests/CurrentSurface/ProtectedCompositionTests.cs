using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.InMemory;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class ProtectedCompositionTests
{
    private static readonly ResourcePoolName Source = ResourcePoolName.Create("source");
    private static readonly ResourcePoolName Spare = ResourcePoolName.Create("spare");
    private static readonly ResourceLeaseRequest First = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Source));
    private static readonly ResourceLeaseRequest Next = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Spare));
    private static readonly WorkflowEventContract Gate =
        WorkflowEventContract.Create(EventName.Create("continue"), EventContractVersion.Initial);
    private static readonly CorrelationId Key = CorrelationId.Create("case");

    private sealed class Rejection(int value) : OrcaCoreException($"REFUSED-{value}", "Rejected");

    // No side effects. Only this fixture knows the rejection was pre-effect.
    // The runtime receives no attestation and must retain the original token.
    private sealed class Submit : IStep<int>
    {
        public bool RejectSecond { get; init; }
        public ConcurrentQueue<(int Item, LeaseProtectionToken Token)> Entries { get; } = new();

        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Entries.Enqueue((context.State, context.ResourceLease!.ProtectionToken));
            var reject = context.State == 1 || (RejectSecond && context.State == 2);
            return ValueTask.FromResult<StepResult>(reject && context.Execution.AttemptNumber == 1
                ? new StepResult.Failed(new Rejection(context.State)) : new StepResult.Completed());
        }
    }

    private sealed class Observe : IStep<int>
    {
        public int Visits;
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Interlocked.Increment(ref Visits);
            context.ReplaceState(context.State + 1);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    [Fact]
    public async Task OversizedProtectedReturnReleasesBeforeFailureIsJoined()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x)
            .Parallel<string>(p => p.Branch<int>(AuthoredBranchId.Create("oversized"), _ => 1,
                    b => b.AcquireResources(First, l => l.Return(_ => new string('x', 270000))))
                .Branch<int>(AuthoredBranchId.Create("other"), _ => 2, b => b.Return(_ => "ok")))
            .WhenAllOutcomes((_, results) => results[0] is BranchOutcome<string>.Failed failed &&
                failed.Failure.Code == "SFE-LIMIT-009" && results[1] is BranchOutcome<string>.Succeeded ? 1 : -1)
            .End(s => s.Value).Build();
        using var host = Worker(new Submit(), catalog => catalog.AddWorkflow(flow));
        await host.StartAsync(ct);
        var definition = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await definition.StartOrGetAsync(1, StartIdempotencyKey.Create("limit"), ct)).GetHandleOrThrow();
        Assert.Equal(1, await instance.WaitForOutputAsync(ct));
        await CheckPools(host, 0, ct);
        await host.StopAsync(ct);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DuplicateWaitDisposesBothProtectedBranchesBeforeRejectingTheRoute(bool uncertain, bool handoff)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var submit = new Submit();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x)
            .Parallel<int>(p => p.Branch<int>(AuthoredBranchId.Create("left"), _ => uncertain ? 1 : 2,
                    b => b.AcquireResources(First, l => l.Then<Submit>().WithRetry(2).Wait(Gate, _ => Key)).Return(s => s.Value))
                .Branch<int>(AuthoredBranchId.Create("right"), _ => 2,
                    b => b.AcquireResources(Next, l => l.Then<Submit>().Wait(Gate, _ => Key)).Return(s => s.Value)))
            .WhenAll((s, _) => s.Value).End(s => s.Value).Build();
        // Withhold the pump until the creating visit returns. A one-command budget
        // forces a worker handoff even when neither branch retries.
        using var host = Worker(submit, c => c.AddWorkflow(flow),
            policy: handoff ? new DurableHostPolicyOptions { MaxCommandsPerSegment = 1 } : null);
        var definition = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var key = StartIdempotencyKey.Create("duplicate-wait");
        if (!uncertain && !handoff)
            await Assert.ThrowsAsync<AmbiguousWaitRegistrationException>(async () =>
                await definition.StartOrGetAsync(0, key, ct));
        var run = (await definition.StartOrGetAsync(0, key, ct)).GetHandleOrThrow();
        if (handoff || uncertain)
            Assert.Null((await run.GetSnapshotAsync(ct)).CompletedAt);
        await host.StartAsync(ct);
        var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () =>
            await run.WaitForOutputAsync(ct));
        Assert.Equal("WF-WAIT-AMBIGUOUS", error.Failure?.Code);
        Assert.Equal(uncertain ? 3 : 2, submit.Entries.Count);
        var terminal = await run.GetSnapshotAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, terminal.Status);
        Assert.Empty(terminal.ActiveWaits);
        var replay = (await definition.StartOrGetAsync(0, key, ct)).GetHandleOrThrow();
        Assert.Equal(run.InstanceId, replay.InstanceId);
        var store = host.Services.GetRequiredService<IWorkflowEventStore>();
        var history = await store.LoadTailAsync(new WorkflowStreamId(run.InstanceId), StreamVersion.Empty, ct);
        var wait = Assert.Single(history.OfType<WorkflowWaitRegisteredEvent>());
        Assert.Equal(Gate.EventName.Value, wait.EventName);
        Assert.Equal(Key, wait.CorrelationId);
        Assert.Equal(WorkflowInstanceStatus.Failed, Assert.Single(history.OfType<WorkflowTerminalEvent>()).Status);
        await CheckPools(host, uncertain ? 1 : 0, ct);
        if (uncertain)
        {
            var original = Assert.Single(submit.Entries.Where(e => e.Item == 1).Select(e => e.Token).Distinct());
            await Confirm(host, original, ct);
            await CheckPools(host, 0, ct);
        }
        await host.StopAsync(ct);
    }

    [Theory]
    [InlineData("sequence", false, false)]
    [InlineData("sequence", true, false)]
    [InlineData("parallel", false, false)]
    [InlineData("parallel", true, false)]
    [InlineData("items", false, false)]
    [InlineData("items", true, false)]
    [InlineData("items", false, true)]
    public async Task QuarantinePermitsOrdinaryContinuationButDefersDependentAcquisition(
        string shape, bool confirmBeforeAdmission, bool cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var submit = new Submit();
        var observe = new Observe();
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x);
        var continuation = shape switch
        {
            "sequence" => start.AcquireResources(First, b => b.Then<Submit>().WithRetry(2)),
            "parallel" => start.Parallel<int>(p => p
                    .Branch<int>(AuthoredBranchId.Create("first"), _ => 1,
                        b => b.AcquireResources(First, l => l.Then<Submit>().WithRetry(2)).Return(s => s.Value))
                    .Branch<int>(AuthoredBranchId.Create("second"), _ => 2,
                        b => b.AcquireResources(Next, l => l.Then<Submit>()).Return(s => s.Value)))
                .WhenAll((_, results) => 10 * results[0].Result + results[1].Result),
            // With one slot, item 2 can acquire only after the failed item has
            // detached. It must not inherit item 1's dependency. The parent must.
            _ => start.ForEach<int, int, int>(_ => new[] { 1, 2 }, ForEachOptions.Create(2, 1), i => i.Item,
                    b => b.AcquireResources(s => s.Value == 1 ? First : Next, l => l.Then<Submit>())
                        .Return(s => s.Value))
                .WhenAllOutcomes((_, results) => results[0] is ForEachItemOutcome<int>.Failed failed &&
                    failed.Failure.Code == "REFUSED-1" && results[1] is ForEachItemOutcome<int>.Succeeded { Result: 2 }
                    ? 12 : -1)
        };
        continuation.Then<Observe>();
        if (confirmBeforeAdmission) continuation.Wait(Gate, _ => Key);
        var flow = continuation.AcquireResources(Next, l => l.Then<Submit>()).End(s => s.Value).Build();
        using var host = Worker(submit, catalog => catalog.AddWorkflow(flow), observe);
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("case"), ct)).GetHandleOrThrow();
        var envelope = await AwaitBlock(host, instance, confirmBeforeAdmission
            ? DurableFiberBlockedReason.Wait : DurableFiberBlockedReason.Predecessor, ct);
        var original = Assert.Single(envelope.OwnedObligations, o => o.LeasePhase == "Quarantined");
        var token = Assert.Single(submit.Entries.Where(e => e.Item == 1).Select(e => e.Token).Distinct());
        Assert.Equal(token.Value, original.ProtectionToken);
        var root = Assert.Single(envelope.Fibers, f => f.FiberId == envelope.RootFiberId);
        if (!confirmBeforeAdmission) Assert.Equal(original.ObligationId, root.Blocked!.ObligationId);
        Assert.DoesNotContain(root.FiberId, envelope.Scheduler.RunnableFiberIds);
        Assert.DoesNotContain(envelope.OwnedObligations, o => o.LeasePhase is "Queued" or "PendingCommit");
        Assert.Equal(1, observe.Visits);
        Assert.Equal(shape == "items" ? 1 : 2, submit.Entries.Count(e => e.Item == 1));
        Assert.Equal(shape == "sequence" ? 0 : 1, submit.Entries.Count(e => e.Item == 2));
        var expected = shape == "sequence" ? 2 : 13;
        Assert.DoesNotContain(submit.Entries, e => e.Item == expected);
        await CheckPools(host, 1, ct);
        if (cancel)
        {
            Assert.Equal(WorkflowCancellationRequestStatus.Requested, await instance.RequestCancellationAsync(ct));
            Assert.Equal(WorkflowInstanceStatus.Cancelled, (await instance.GetSnapshotAsync(ct)).Status);
            await CheckPools(host, 1, ct);
        }
        await Confirm(host, token, ct);
        if (confirmBeforeAdmission) await Resume(host, instance, ct);
        if (!cancel)
        {
            Assert.Equal(expected, await instance.WaitForOutputAsync(ct));
            Assert.NotEqual(token, Assert.Single(submit.Entries, e => e.Item == expected).Token);
        }
        else
        {
            Assert.Equal(WorkflowInstanceStatus.Cancelled, (await instance.GetSnapshotAsync(ct)).Status);
            Assert.DoesNotContain(submit.Entries, e => e.Item == expected);
        }
        await CheckPools(host, 0, ct);
        await host.StopAsync(ct);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("AC", "AC-674")]
    public async Task ReversedBranchCompletionPreservesOrderedFailuresAndSiblingRights(bool inspect, bool multiple)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var submit = new Submit { RejectSecond = multiple };
        var first = AuthoredBranchId.Create("first");
        var second = AuthoredBranchId.Create("second");
        var branches = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
            .Parallel<int>(p => p
                .Branch<int>(first, _ => 1, b => b.Wait(Gate, _ => Key)
                    .AcquireResources(First, l => l.Then<Submit>()).Return(s => s.Value))
                .Branch<int>(second, _ => 2, b => b.AcquireResources(Next, l => l.Then<Submit>()).Return(s => s.Value)));
        var flow = (inspect
            ? branches.WhenAllOutcomes((_, results) =>
            {
                Assert.Equal(first, results[0].BranchId);
                Assert.Equal(second, results[1].BranchId);
                Assert.Equal("REFUSED-1", Assert.IsType<BranchOutcome<int>.Failed>(results[0]).Failure.Code);
                if (multiple) Assert.Equal("REFUSED-2", Assert.IsType<BranchOutcome<int>.Failed>(results[1]).Failure.Code);
                else Assert.Equal(2, Assert.IsType<BranchOutcome<int>.Succeeded>(results[1]).Result);
                return results.Count;
            })
            : branches.WhenAll((_, _) => throw new InvalidOperationException("A failed join cannot invoke its merge.")))
            .End(s => s.Value).Build();
        using var host = Worker(submit, catalog => catalog.AddWorkflow(flow));
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await handle.StartOrGetAsync(0, StartIdempotencyKey.Create("join"), ct)).GetHandleOrThrow();
        await AwaitCheckpoint(host, instance, envelope =>
            envelope.Fibers.Any(f => f.Blocked?.Reason == DurableFiberBlockedReason.Wait) &&
            envelope.Fibers.Any(f => f.Phase == (multiple ? DurableFiberPhase.Failed : DurableFiberPhase.Completed)),
            "waiting branch and settled sibling", ct);
        Assert.Equal(2, Assert.Single(submit.Entries).Item);
        await Resume(host, instance, ct);
        if (inspect) Assert.Equal(2, await instance.WaitForOutputAsync(ct));
        else
        {
            var error = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () => await instance.WaitForOutputAsync(ct));
            Assert.NotNull(error.Failure);
            Assert.Equal(multiple ? "SFE-JOIN-FAILED" : "REFUSED-1", error.Failure.Code);
            if (multiple)
                Assert.Equal(new[] { "REFUSED-1", "REFUSED-2" }, error.Failure.Causes.Select(f => f.Code));
            else Assert.Equal(first, Assert.IsType<FailureOccurrence.Branch>(error.Failure.Occurrence).BranchId);
        }
        Assert.Equal(new[] { 2, 1 }, submit.Entries.Select(e => e.Item));
        foreach (var entry in submit.Entries.Where(e => multiple || e.Item == 1))
            await Confirm(host, entry.Token, ct);
        await CheckPools(host, 0, ct);
        await host.StopAsync(ct);
    }

    [Fact]
    public async Task NextLoopVisitCannotAcquireAnotherPoolUntilThePriorVisitIsConfirmed()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var submit = new Submit();
        var observe = new Observe();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
            .While(s => s.Value <= 2, loop => loop
                .AcquireResources(s => s.Value == 1 ? First : Next, l => l.Then<Submit>().WithRetry(2))
                .Then<Observe>())
            .End(s => s.Value).Build();
        using var host = Worker(submit, catalog => catalog.AddWorkflow(flow), observe);
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("loop"), ct)).GetHandleOrThrow();
        await AwaitBlock(host, instance, DurableFiberBlockedReason.Predecessor, ct);
        Assert.Equal(1, observe.Visits);
        Assert.Equal(new[] { 1, 1 }, submit.Entries.Select(e => e.Item));
        await CheckPools(host, 1, ct);
        await Confirm(host, Assert.Single(submit.Entries.Select(e => e.Token).Distinct()), ct);
        Assert.Equal(3, await instance.WaitForOutputAsync(ct));
        Assert.Equal(2, observe.Visits);
        Assert.Equal(new[] { 1, 1, 2 }, submit.Entries.Select(e => e.Item));
        await CheckPools(host, 0, ct);
        await host.StopAsync(ct);
    }

    [Fact]
    public async Task DetachedItemStillPreventsGenerationRolloverAfterItsScopeIsGone()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        var submit = new Submit();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x)
            .ForEach<int, int, int>(_ => new[] { 1 }, ForEachOptions.Create(1, 1), i => i.Item,
                b => b.AcquireResources(First, l => l.Then<Submit>()).Return(s => s.Value))
            .WhenAllOutcomes((_, results) => results.Count)
            .ContinueAsNew(s => s.Value + 1).Build();
        using var host = Worker(submit, catalog => catalog.AddWorkflow(flow));
        await host.StartAsync(ct);
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        var instance = (await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("rollover"), ct)).GetHandleOrThrow();
        while ((await instance.GetSnapshotAsync(ct)).CompletedAt is null)
            await Task.Delay(TimeSpan.FromMilliseconds(15), TimeProvider.System, ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, (await instance.GetSnapshotAsync(ct)).Status);
        var store = host.Services.GetRequiredService<IWorkflowEventStore>();
        var checkpoint = (await store.LoadCheckpointAsync(instance.InstanceId, ct)).Value;
        Assert.Contains("SFE-RUN-001", checkpoint.ErrorSummary);
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        Assert.Equal(0, envelope.ContinueAsNewGeneration);
        var token = Assert.Single(submit.Entries).Token;
        Assert.Equal(token.Value, Assert.Single(envelope.OwnedObligations, o => o.LeasePhase == "Quarantined").ProtectionToken);
        await CheckPools(host, 1, ct);
        await Confirm(host, token, ct);
        await CheckPools(host, 0, ct);
        await host.StopAsync(ct);
    }

    private static Task<DurableExecutionEnvelopeV2> AwaitBlock(IHost host, WorkflowInstanceHandle<int> instance,
        DurableFiberBlockedReason reason, CancellationToken ct) =>
        AwaitCheckpoint(host, instance, envelope =>
            envelope.Fibers.Any(f => f.FiberId == envelope.RootFiberId && f.Blocked?.Reason == reason),
            reason.ToString(), ct);

    private static async Task<DurableExecutionEnvelopeV2> AwaitCheckpoint(IHost host, WorkflowInstanceHandle<int> instance,
        Func<DurableExecutionEnvelopeV2, bool> ready, string expected, CancellationToken ct)
    {
        var store = host.Services.GetRequiredService<IWorkflowEventStore>();
        var seen = false;
        while (true)
        {
            // A competing activation may still be writing the first checkpoint when start returns.
            var checkpoint = await store.LoadCheckpointAsync(instance.InstanceId, ct);
            if (checkpoint.HasValue)
            {
                seen = true;
                var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload);
                if (ready(envelope)) return envelope;
            }
            else
            {
                Assert.False(seen, "A previously observed checkpoint disappeared.");
            }
            var snapshot = await instance.GetSnapshotAsync(ct);
            Assert.True(snapshot.CompletedAt is null, $"Expected {expected}, observed {snapshot.Status} {snapshot.Failure?.Code}");
            await Task.Delay(TimeSpan.FromMilliseconds(15), TimeProvider.System, ct);
        }
    }

    private static async Task CheckPools(IHost host, int held, CancellationToken ct)
    {
        var pools = host.Services.GetRequiredService<IDurableResourcePoolManagement>();
        var source = await pools.GetAsync(Source, ct);
        var spare = await pools.GetAsync(Spare, ct);
        Assert.Equal(held, source.ReservedUnits);
        Assert.Equal(0, spare.ReservedUnits);
        Assert.Equal(0, source.QueuedRequestCount);
        Assert.Equal(0, spare.QueuedRequestCount);
    }

    private static async Task Confirm(IHost host, LeaseProtectionToken token, CancellationToken ct)
    {
        var recovery = host.Services.GetRequiredService<IDurableResourceLeaseRecovery>();
        var id = StopConfirmationId.Create("confirmed-" + token.Value);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await recovery.ConfirmProtectedWorkStoppedAsync(token, id, ct));
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            await recovery.ConfirmProtectedWorkStoppedAsync(token, id, ct));
    }

    private static async Task Resume(IHost host, WorkflowInstanceHandle<int> instance, CancellationToken ct)
    {
        var ingress = host.Services.GetRequiredService<IWorkflowEventIngress>();
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(
            WorkflowInboundEvent.Create(Gate, EventId.Create("resume"), Key, null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(instance.InstanceId)), ct));
    }

    private static IHost Worker(Submit submit, Action<OrcaCoreDurableEngineBuilder> register,
        Observe? observe = null, DurableHostPolicyOptions? policy = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddOrcaCoreInMemoryDurableProvider();
        builder.Services.AddSingleton(submit).AddOrcaCoreEventReader(Gate);
        if (observe is not null) builder.Services.AddSingleton(observe);
        register(builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            OperatingPolicy = policy ?? new(),
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("composition"),
                Pools = [
                    DurableResourcePoolDefinition.Create(Source, 1, TimeSpan.FromMinutes(10)),
                    DurableResourcePoolDefinition.Create(Spare, 1, TimeSpan.FromMinutes(10))]
            }
        }));
        return builder.Build();
    }
}
