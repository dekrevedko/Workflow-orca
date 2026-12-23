using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore.Engine.Ephemeral.Governance;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.Engine.Ephemeral.Tests.Governance;

public sealed class ExecutionResourceTests
{
    private static readonly ExecutionResourceName Db = ExecutionResourceName.Create("orders-db");
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [UsesResource("orders-db")]
    private sealed class Save : IStep<string>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token) =>
            ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }

    private sealed class Plain : IStep<string>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token) =>
            ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }

    [Fact]
    [Trait("AC", "AC-699")]
    public void ExactDefaultCoalescesAndIllegalCompositionsFail()
    {
        var id = DefinitionId.New();
        EphemeralWorkflowBuilder<string, string> Start() =>
            Workflow.Ephemeral<string>(id, DefinitionVersion.Initial).Init<string>(s => s);
        DefinitionFingerprint Fingerprint(EphemeralWorkflowBuilder<string, string> builder) =>
            builder.End(s => s.Value).Build().DefinitionFingerprint;
        Assert.Equal(Fingerprint(Start().Then<Save>()), Fingerprint(Start().Then<Save>().UsingResource(Db)));
        Assert.NotEqual(Fingerprint(Start().Then<Plain>()), Fingerprint(Start().Then<Plain>().UsingResource(Db)));
        Assert.NotEqual(Fingerprint(Start().Then<Plain>().UsingResource(Db).Then<Plain>()),
            Fingerprint(Start().Then<Plain>().Then<Plain>().UsingResource(Db)));
        Assert.Throws<WorkflowDefinitionException>(() => Start().Then<Save>().UsingResource(Db, "slow"));
        Assert.Throws<WorkflowDefinitionException>(() => Start().Then<Plain>().UsingResource(Db).UsingResource(Db));
        Assert.Throws<WorkflowDefinitionException>(() => Start().Then(_ => ValueTask.CompletedTask).UsingResource(Db));
        Assert.Throws<WorkflowDefinitionException>(() => Start().Then<Save>().WithTransientPool(TransientPoolName.Create("x")));
        Assert.Throws<WorkflowDefinitionException>(() => Start().Then<Plain>().WithTransientPool(TransientPoolName.Create("x")).UsingResource(Db));
    }

    [Fact]
    [Trait("AC", "AC-700")]
    public void CatalogRejectsAmbiguityAndPreflightReportsMissingBinding()
    {
        Assert.ThrowsAny<ArgumentException>(() => ExecutionResourceCatalog.Create(b => b.For(Db).OnThisHost().MaxStartsPerLane(2, Minute)));
        Assert.ThrowsAny<ArgumentException>(() => ExecutionResourceCatalog.Create(b => b.For(Db).OnThisHost().MaxConcurrent(1).ForClass("slow").MaxConcurrent(2)));
        Assert.ThrowsAny<ArgumentException>(() => ExecutionResourceCatalog.Create(b => b.For(Db).OnThisHost().MaxStarts(1, Minute).MaxStartsPerLane(1, Minute)));
        Assert.ThrowsAny<ArgumentException>(() => ExecutionResourceCatalog.Create(b =>
        {
            b.For(Db).OnThisHost().MaxConcurrent(4);
            b.For(ExecutionResourceName.Create("orders-db")).OnThisHost().MaxConcurrent(2);
        }));
        var distributed = ExecutionResourceCatalog.Create(b => b.For(Db).Distributed().MaxConcurrent(4));
        Assert.ThrowsAny<ArgumentException>(() => new ServiceCollection().AddOrcaCoreEphemeralEngine(
            new EphemeralEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ExecutionResources = distributed, TransientPools = []
            }));
        var services = new ServiceCollection();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            TransientPools = []
        });
        using var provider = services.BuildServiceProvider();
        var def = Workflow.Ephemeral<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(s => s).Then<Save>().End(s => s.Value).Build();
        var result = provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(def);
        var failure = Assert.Throws<WorkflowDefinitionHostCompatibilityException>(() => result.GetHandleOrThrow());
        var issues = Assert.IsType<DefinitionHostCompatibilityFailure.ExecutionResources>(failure.Failure).Issues;
        Assert.Equal(ExecutionResourceIssueReason.MissingKey, Assert.Single(issues).Reason);

        ExecutionResourceProfileBuilder? captured = null;
        var local = ExecutionResourceCatalog.Create(b => captured = b.For(Db).OnThisHost().MaxConcurrent(4));
        captured!.ForClass("slow").MaxConcurrent(2);
        var configured = new ServiceCollection();
        configured.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new()
            {
                MaxConcurrentExecutionPathsPerInstance = 1,
                StepThrottles = [StepExecutionThrottle.For<Save>(1)]
            },
            ExecutionResources = local, TransientPools = []
        });
        using var second = configured.BuildServiceProvider();
        var invalid = Workflow.Ephemeral<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(s => s).Then<Save>().Then<Plain>().UsingResource(Db, "slow").End(s => s.Value).Build();
        var rejected = second.GetRequiredService<IWorkflowDefinitionRegistry>().Register(invalid);
        var conflicts = Assert.Throws<WorkflowDefinitionHostCompatibilityException>(() => rejected.GetHandleOrThrow());
        Assert.Collection(Assert.IsType<DefinitionHostCompatibilityFailure.ExecutionResources>(conflicts.Failure).Issues,
            issue => Assert.Equal(ExecutionResourceIssueReason.LegacyThrottleConflict, issue.Reason),
            issue => Assert.Equal(ExecutionResourceIssueReason.UnknownClass, issue.Reason));
    }

    [Fact]
    [Trait("AC", "AC-701")]
    public async Task CombinedClassCeilingSkipsOnlyBlockedWorkAndPreservesQueueOrder()
    {
        var clock = new FakeTimeProvider();
        var budget = Budget(clock, p => p.MaxConcurrent(2).ForClass("slow").MaxConcurrent(1));
        await using var active = await Enter(budget, "slow");
        var older = Enter(budget, "slow");
        await using var fast = await Enter(budget);
        var younger = Enter(budget, "slow");
        Assert.False(older.IsCompleted);
        await active.DisposeAsync();
        await using var next = await older.WaitAsync(Ct);
        Assert.False(younger.IsCompleted);
        await next.DisposeAsync();
        await using var last = await younger.WaitAsync(Ct);
    }

    [Theory]
    [InlineData(false, 10)]
    [InlineData(true, 40)]
    public async Task ExactRollingBoundaryAndCancellation(bool lanes, int starts)
    {
        var clock = new FakeTimeProvider();
        var budget = Budget(clock, p =>
        {
            if (lanes) p.MaxConcurrent(4).MaxStartsPerLane(10, Minute);
            else p.MaxStarts(10, Minute);
        });
        for (var i = 0; i < starts; i++)
        {
            await using var entry = await Enter(budget);
        }
        using var cancel = new CancellationTokenSource();
        var cancelled = budget.AcquireAsync(null, cancel.Token);
        var waiting = Enter(budget);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        clock.Advance(Minute - TimeSpan.FromTicks(1));
        Assert.False(waiting.IsCompleted);
        clock.Advance(TimeSpan.FromTicks(1));
        await using var granted = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task UnusedReservationDoesNotChargeAndAnotherHostIsIndependent()
    {
        var clock = new FakeTimeProvider();
        static void Configure(ExecutionResourceProfileBuilder p) => p.MaxStarts(1, Minute);
        var budget = Budget(clock, Configure);
        var tentative = await budget.AcquireAsync(null, Ct);
        var waiting = Enter(budget);
        clock.Advance(Minute);
        Assert.False(waiting.IsCompleted);
        await tentative.DisposeAsync();
        await using var admitted = await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await using var independent = await Enter(Budget(clock, Configure));
        admitted.Authorize();
        var next = Enter(budget);
        Assert.False(next.IsCompleted);
        clock.Advance(Minute);
        await using var afterWindow = await next.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    private sealed class Policy(Func<AdmissionSnapshot, AdmissionDecision> evaluate) : IAdmissionPolicy
    {
        public AdmissionDecision Evaluate(AdmissionSnapshot snapshot) => evaluate(snapshot);
    }

    [Fact]
    public async Task StaleEligibilityIsDiscardedAndCancellationWakesDemandWaiter()
    {
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var calls = 0;
        var policy = new Policy(snapshot =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                resume.Wait(Ct);
            }
            if (snapshot.Demand["urgent"] == 0) return new AdmissionDecision.Eligible(Minute);
            if (snapshot.WorkloadClass == "urgent") waiting.TrySetResult();
            return new AdmissionDecision.WaitForChange(AdmissionChange.Demand, Minute);
        });
        var budget = Budget(clock, p =>
        {
            p.MaxConcurrent(1).WithPolicy("urgent", 1, "v1", policy);
            p.ForClass("urgent");
        });
        var first = Enter(budget);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        using var cancel = new CancellationTokenSource();
        var urgent = budget.AcquireAsync("urgent", cancel.Token);
        resume.Set();
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(first.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => urgent);
        await using var winner = await first.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(calls >= 4);
    }

    [Fact]
    public async Task EarlierReviewDuringPolicyCallbackPreventsBarging()
    {
        var clock = new FakeTimeProvider();
        var policy = new Policy(snapshot =>
        {
            if (snapshot.WorkloadClass == "older" && snapshot.WaitAge < TimeSpan.FromSeconds(1))
                return new AdmissionDecision.DeferFor(TimeSpan.FromSeconds(1));
            if (snapshot.WorkloadClass is null && snapshot.WaitAge == TimeSpan.Zero)
                clock.Advance(TimeSpan.FromSeconds(1));
            return new AdmissionDecision.Eligible(Minute);
        });
        var budget = Budget(clock, p =>
        {
            p.MaxConcurrent(1).WithPolicy("age", 1, "v1", policy);
            p.ForClass("older");
        });
        var first = Enter(budget, "older");
        var later = Enter(budget);
        await using var older = await first.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(later.IsCompleted);
        await older.DisposeAsync();
        await using var younger = await later.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task ExpiredProvisionalDecisionCannotConsumeTheOnlyStart()
    {
        var clock = new FakeTimeProvider();
        var policy = new Policy(_ => new AdmissionDecision.Eligible(TimeSpan.FromSeconds(1)));
        var budget = Budget(clock, p => p.MaxStarts(1, Minute).WithPolicy("expiry", 1, "v1", policy));
        await using var provisional = await budget.AcquireAsync(null, Ct);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(provisional.Authorize());
        await provisional.DisposeAsync();
        await using var fresh = await Enter(budget).WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task FaultsAndInvalidDecisionsDoNotSpendStarts()
    {
        var clock = new FakeTimeProvider();
        var observed = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orcacore.execution_resource.policy_decisions")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "outcome" && tag.Value is "fault") observed.Writer.TryWrite(true);
        });
        listener.Start();
        var calls = 0;
        var policy = new Policy(_ => Interlocked.Increment(ref calls) switch
        {
            1 => throw new InvalidOperationException(),
            2 => new AdmissionDecision.DeferFor(TimeSpan.Zero),
            _ => new AdmissionDecision.Eligible(Minute)
        });
        var budget = Budget(clock, p => p.MaxStarts(1, Minute).WithPolicy("retry", 1, "v1", policy));
        var next = Enter(budget);
        for (var i = 0; i < 2; i++)
        {
            await observed.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.False(next.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        await using var admitted = await next.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(3, calls);
        Assert.False(budget.TryAcquire(null, out _));
    }

    private static LocalResourceBudget Budget(TimeProvider clock, Action<ExecutionResourceProfileBuilder> configure)
    {
        var catalog = ExecutionResourceCatalog.Create(b => configure(b.For(Db).OnThisHost()));
        return new LocalResourceBudget(catalog, Db, clock);
    }

    private static async Task<GovernanceLease> Enter(LocalResourceBudget budget, string? workload = null)
    {
        var lease = await budget.AcquireAsync(workload, Ct);
        Assert.True(lease.Authorize());
        return lease;
    }
}
