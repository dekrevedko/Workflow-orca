using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.ProviderCertification;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class ResourceLeaseRecoveryTests : IAsyncLifetime
{
    private readonly JobDatabase database = new();
    private static readonly ResourcePoolName Press = ResourcePoolName.Create("press");
    private static readonly ResourcePoolName Crane = ResourcePoolName.Create("crane");
    private static readonly WorkflowEventContract Ready =
        WorkflowEventContract.Create(EventName.Create("warehouse-release"), EventContractVersion.Initial);

    public ValueTask InitializeAsync() => database.InitializeAsync();
    public ValueTask DisposeAsync() => database.DisposeAsync();

    public sealed record Work(string Reference, int PressUnits, int CraneUnits, int Visits = 0);
    public sealed class Journal
    {
        public ConcurrentQueue<(string Reference, string Operation, LeaseProtectionToken Token)> Posts { get; } = new();
        public ConcurrentQueue<string> Unprotected { get; } = new();
    }

    public sealed class ProtectedPost(Journal journal) : IStep<Work>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Work> context, CancellationToken token)
        {
            var lease = context.ResourceLease ?? throw new InvalidOperationException("Missing protected-work token.");
            journal.Posts.Enqueue((context.State.Reference, context.Execution.OperationId.Value, lease.ProtectionToken));
            context.ReplaceState(context.State with { Visits = context.State.Visits + 1 });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    public sealed class UnprotectedPost(Journal journal) : IStep<Work>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Work> context, CancellationToken token)
        {
            Assert.Null(context.ResourceLease);
            journal.Unprotected.Enqueue(context.State.Reference);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static ResourceLeaseRequest Select(Work work)
    {
        var requirements = new List<ResourceLeaseRequirement>();
        if (work.PressUnits > 0) requirements.Add(ResourceLeaseRequirement.Require(Press, work.PressUnits));
        if (work.CraneUnits > 0) requirements.Add(ResourceLeaseRequirement.Require(Crane, work.CraneUnits));
        return ResourceLeaseRequest.Create(requirements[0], requirements.Skip(1).ToArray());
    }

    private static DurableWorkflowDefinition<Work, int> WaitingDefinition() =>
        Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work)
            .AcquireResources(s => Select(s.Value), scope => scope
                .Wait(Ready, s => CorrelationId.Create(s.Value.Reference))
                .Then<ProtectedPost>())
            .End(s => s.Value.Visits).Build();

    private static DurableResourcePoolOptions Pools(int press = 1, int crane = 1, TimeSpan? pressReview = null, TimeSpan? craneReview = null) =>
        new()
        {
            PartitionId = ResourceGovernancePartitionId.Create("warehouse"),
            Pools =
            [
                DurableResourcePoolDefinition.Create(Press, press, pressReview ?? TimeSpan.FromMinutes(10)),
                DurableResourcePoolDefinition.Create(Crane, crane, craneReview ?? TimeSpan.FromMinutes(10))
            ]
        };

    private static Action<IServiceCollection> Configure(Journal journal) => services =>
        services.AddSingleton(journal).AddOrcaCoreEventReader(Ready)
            .AddTransient<ProtectedPost>().AddTransient<UnprotectedPost>();

    private static CancellationTokenSource Budget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        return budget;
    }

    private static IDurableResourcePoolManagement Management(IHost host) =>
        host.Services.GetRequiredService<IDurableResourcePoolManagement>();

    private static IDurableResourceLeaseDiagnostics Diagnostics(IHost host) =>
        host.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>();

    private static IDurableResourceLeaseRecovery Recovery(IHost host) =>
        host.Services.GetRequiredService<IDurableResourceLeaseRecovery>();

    private static async Task<DurableResourceLeaseObligationSnapshot[]> Leases(IHost host, CancellationToken token)
    {
        var result = new List<DurableResourceLeaseObligationSnapshot>();
        await foreach (var lease in Diagnostics(host).EnumerateOutstandingAsync(token))
            result.Add(lease);
        return result.ToArray();
    }

    private static async Task<DurableResourceLeaseObligationSnapshot> WaitForLease(IHost host,
        InstanceId id, Func<DurableResourceLeaseObligationSnapshot, bool> predicate, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        while (true)
        {
            var snapshots = await Leases(host, budget.Token);
            var found = snapshots.SingleOrDefault(lease => lease.InstanceId.Equals(id) && predicate(lease));
            if (found is not null) return found;
            await Task.Delay(TimeSpan.FromMilliseconds(40), TimeProvider.System, budget.Token);
        }
    }

    private static Task<DurableResourceLeaseObligationSnapshot> Held(IHost host, InstanceId id, CancellationToken token) =>
        WaitForLease(host, id, lease => lease.Status is DurableResourceLeaseObligationStatus.Held
            or DurableResourceLeaseObligationStatus.ReviewMarked, token);

    private static Task<DurableResourceLeaseObligationSnapshot> Queued(IHost host, InstanceId id, CancellationToken token) =>
        WaitForLease(host, id, lease => lease.Status == DurableResourceLeaseObligationStatus.Queued, token);

    private static async Task<DurableResourceLeaseObligationSnapshot?> ReadQueuedInPools(IHost host,
        InstanceId id, int depth, CancellationToken token, params ResourcePoolName[] pools)
    {
        var lease = (await Leases(host, token)).SingleOrDefault(item => item.InstanceId.Equals(id) &&
            item.Status == DurableResourceLeaseObligationStatus.Queued);
        if (lease is null) return null;

        // The workflow records its obligation before the pool append. These fixtures
        // control every arrival, so depth identifies the head or the next request.
        foreach (var pool in pools)
            if ((await Management(host).GetAsync(pool, token)).QueuedRequestCount < depth)
                return null;
        return lease;
    }

    private static async Task<DurableResourceLeaseObligationSnapshot> QueuedInPools(IHost host,
        WorkflowInstanceHandle handle, int depth, CancellationToken token, params ResourcePoolName[] pools)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        while (true)
        {
            var lease = await ReadQueuedInPools(host, handle.InstanceId, depth, budget.Token, pools);
            if (lease is not null) return lease;
            Assert.Null((await handle.GetSnapshotAsync(budget.Token)).CompletedAt);
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, budget.Token);
        }
    }

    private static async Task Signal(IHost host, WorkflowInstanceHandle handle, string reference, CancellationToken token)
    {
        var acceptance = await host.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(
            WorkflowInboundEvent.Create(Ready, EventId.Create(Guid.NewGuid().ToString("N")),
                CorrelationId.Create(reference), null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(handle.InstanceId)), token);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(acceptance);
    }

    private static async Task<WorkflowInstanceSnapshot> Terminal(WorkflowInstanceHandle handle, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            var snapshot = await handle.GetSnapshotAsync(budget.Token);
            if (snapshot.CompletedAt is not null) return snapshot;
            await Task.Delay(TimeSpan.FromMilliseconds(40), TimeProvider.System, budget.Token);
        }
    }

    private static async Task AssertPool(IHost host, ResourcePoolName pool,
        int capacity, int reserved, int debt, int queued, CancellationToken token)
    {
        var snapshot = await Management(host).GetAsync(pool, token);
        Assert.Equal((capacity, reserved, debt, queued),
            (snapshot.ConfiguredCapacity, snapshot.ReservedUnits, snapshot.ResizeDebt, snapshot.QueuedRequestCount));
    }

    [Fact]
    public async Task MultiPoolAtomicReservationDoesNotPartiallyHoldTheFreeCraneOrBypassHead()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        await using var cluster = new RecoveryWorkers<Work, int>(database, WaitingDefinition(), Configure(journal), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var third = await cluster.AddAsync(ct);
        var blocker = await cluster.StartAsync(first, new("press-only", 1, 0), "press-only", ct);
        await Held(first, blocker.InstanceId, ct);

        var head = await cluster.StartAsync(second, new("full-rig", 1, 1), "full-rig", ct);
        var pending = await QueuedInPools(second, head, 1, ct, Press, Crane);
        Assert.Empty(pending.Tickets);
        var tail = await cluster.StartAsync(third, new("crane-only", 0, 1), "crane-only", ct);
        await QueuedInPools(third, tail, 2, ct, Crane);
        await AssertPool(first, Crane, 1, 0, 0, 2, ct);
        await Signal(second, blocker, "press-only", ct);
        Assert.Equal(1, await blocker.WaitForOutputAsync(ct));
        var granted = await Held(third, head.InstanceId, ct);
        Assert.Equal(2, granted.Tickets.Count);
        Assert.Equal(pending.ProtectionToken, granted.ProtectionToken);
        await Queued(third, tail.InstanceId, ct);
        await Signal(third, head, "full-rig", ct);
        Assert.Equal(1, await head.WaitForOutputAsync(ct));
        await Held(first, tail.InstanceId, ct);
        await Signal(first, tail, "crane-only", ct);
        Assert.Equal(1, await tail.WaitForOutputAsync(ct));
        await AssertPool(first, Press, 1, 0, 0, 0, ct);
        await AssertPool(first, Crane, 1, 0, 0, 0, ct);
    }

    [Fact]
    public async Task CancellingQueuedTwoPoolOrderRemovesItsHeadPositionAcrossWorkers()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        await using var cluster = new RecoveryWorkers<Work, int>(database, WaitingDefinition(), Configure(journal), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var blocker = await cluster.StartAsync(first, new("busy-press", 1, 0), "busy-press", ct);
        await Held(first, blocker.InstanceId, ct);
        var obsolete = await cluster.StartAsync(first, new("obsolete", 1, 1), "obsolete", ct);
        var queued = await QueuedInPools(second, obsolete, 1, ct, Press, Crane);
        var alternative = await cluster.StartAsync(second, new("alternative", 0, 1), "alternative", ct);
        await QueuedInPools(second, alternative, 2, ct, Crane);
        var remote = await cluster.ReopenAsync(second, obsolete.InstanceId, ct);
        await remote.RequestCancellationAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await Terminal(remote, ct)).Status);
        await Held(second, alternative.InstanceId, ct);
        Assert.DoesNotContain(await Leases(second, ct), lease => lease.ProtectionToken.Equals(queued.ProtectionToken));
        await AssertPool(second, Press, 1, 1, 0, 0, ct);
        await AssertPool(second, Crane, 1, 1, 0, 0, ct);
        await Signal(first, blocker, "busy-press", ct);
        await Signal(second, alternative, "alternative", ct);
        Assert.Equal(1, await blocker.WaitForOutputAsync(ct));
        Assert.Equal(1, await alternative.WaitForOutputAsync(ct));
        Assert.DoesNotContain(journal.Posts, post => post.Reference == "obsolete");
    }

    [Fact]
    public async Task CapacityShrinkRetainsThreeUnitTicketAndDebtAcrossHostReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        await using var cluster = new RecoveryWorkers<Work, int>(database, WaitingDefinition(), Configure(journal), Pools(press: 3));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var work = await cluster.StartAsync(first, new("large-order", 3, 0), "large-order", ct);
        var ticket = Assert.Single((await Held(second, work.InstanceId, ct)).Tickets);
        var resize = ResourcePoolOperationId.Create("shrink-press");
        var original = Assert.IsType<DurableResourcePoolResizeResult.Applied>(
            await Management(second).ResizeAsync(Press, 1, resize, ct));
        Assert.Equal(2, original.Snapshot.ResizeDebt);
        var next = await cluster.StartAsync(second, new("small-order", 1, 0), "small-order", ct);
        await QueuedInPools(first, next, 1, ct, Press);
        await cluster.RemoveAsync(first);
        await cluster.RemoveAsync(second);
        var replacement = await cluster.AddAsync(ct);
        var remote = await cluster.ReopenAsync(replacement, work.InstanceId, ct);
        var nextRemote = await cluster.ReopenAsync(replacement, next.InstanceId, ct);
        await AssertPool(replacement, Press, 1, 3, 2, 1, ct);
        Assert.Equal(ticket.TicketId, Assert.Single((await Held(replacement, work.InstanceId, ct)).Tickets).TicketId);
        Assert.Equal(original, await Management(replacement).ResizeAsync(Press, 1, resize, ct));
        await Signal(replacement, remote, "large-order", ct);
        Assert.Equal(1, await remote.WaitForOutputAsync(ct));
        await Held(replacement, nextRemote.InstanceId, ct);
        await AssertPool(replacement, Press, 1, 1, 0, 0, ct);
        await Signal(replacement, nextRemote, "small-order", ct);
        Assert.Equal(1, await nextRemote.WaitForOutputAsync(ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpwardResizePromotesQueuedAtomicRequestWithoutRequiringAnotherWorkflowEvent(bool holdDemand)
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var owner = holdDemand ? new StorageReservationProbe.StartHandoff() : null;
        await using var cluster = new RecoveryWorkers<Work, int>(database, WaitingDefinition(), services =>
        {
            Configure(journal)(services);
            owner?.Register(services);
        }, Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var job = await cluster.StartAsync(first, new("large-rig", 2, 1), "large-rig", ct);
        DurableResourceLeaseObligationSnapshot? beforeAppend = null;
        if (owner is not null)
        {
            // Hold the pool append while the workflow can still commit its queued obligation.
            await using var connection = await database.Data.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            try
            {
                await using var hold = new Npgsql.NpgsqlCommand(
                    "LOCK TABLE orcacore_resource_governance_records IN SHARE MODE", connection, transaction);
                await hold.ExecuteNonQueryAsync(ct);
                await owner.ReleaseAsync(job.InstanceId, first.Services, ct);
                beforeAppend = await Queued(second, job.InstanceId, ct);
                Assert.Empty(beforeAppend.Tickets);
                await AssertPool(second, Press, 1, 0, 0, 0, ct);
                await AssertPool(second, Crane, 1, 0, 0, 0, ct);
                Assert.Null(await ReadQueuedInPools(second, job.InstanceId, 1, ct, Press, Crane));
            }
            finally { await transaction.RollbackAsync(CancellationToken.None); }
        }
        var waiting = await QueuedInPools(second, job, 1, ct, Press, Crane);
        if (beforeAppend is not null) Assert.Equal(beforeAppend.ProtectionToken, waiting.ProtectionToken);
        Assert.Empty(waiting.Tickets);
        await AssertPool(first, Press, 1, 0, 0, 1, ct);
        await AssertPool(first, Crane, 1, 0, 0, 1, ct);
        var resize = Assert.IsType<DurableResourcePoolResizeResult.Applied>(
            await Management(second).ResizeAsync(Press, 2, ResourcePoolOperationId.Create("bigger-press"), ct));
        Assert.Equal(2, resize.Snapshot.ConfiguredCapacity);
        var held = await Held(first, job.InstanceId, ct);
        Assert.Equal(waiting.ProtectionToken, held.ProtectionToken);
        Assert.Equal(2, held.Tickets.Count);
        await AssertPool(first, Press, 2, 2, 0, 0, ct);
        await AssertPool(first, Crane, 1, 1, 0, 0, ct);
        await Signal(second, job, "large-rig", ct);
        Assert.Equal(1, await job.WaitForOutputAsync(ct));
    }

    [Fact]
    [Trait("KnownIssue", "127")]
    public async Task MixedPoolReviewDeadlinesMarkOnlyDueTicketsAndDoNotReclaimCapacity()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var pools = Pools(pressReview: TimeSpan.FromMilliseconds(200), craneReview: TimeSpan.FromMinutes(10));
        await using var cluster = new RecoveryWorkers<Work, int>(database, WaitingDefinition(), Configure(journal), pools);
        var first = await cluster.AddAsync(ct);
        var machine = await cluster.StartAsync(first, new("mixed-review", 1, 1), "mixed-review", ct);
        var lease = await Held(first, machine.InstanceId, ct);
        var press = Assert.Single(lease.Tickets, t => t.Pool.Equals(Press));
        var crane = Assert.Single(lease.Tickets, t => t.Pool.Equals(Crane));
        Assert.True(press.ReviewDeadline < crane.ReviewDeadline);
        await cluster.RemoveAsync(first);
        await Task.Delay(TimeSpan.FromMilliseconds(350), TimeProvider.System, ct);
        var second = await cluster.AddAsync(ct);
        var remote = await cluster.ReopenAsync(second, machine.InstanceId, ct);
        var marked = await WaitForLease(second, machine.InstanceId,
            row => row.Tickets.Any(t => t.Pool.Equals(Press) && t.ReviewMarked), ct);
        Assert.False(Assert.Single(marked.Tickets, t => t.Pool.Equals(Crane)).ReviewMarked);
        var byToken = await Diagnostics(second).GetAsync(marked.ProtectionToken, ct);
        Assert.NotNull(byToken);
        Assert.Equal(DurableResourceLeaseObligationStatus.ReviewMarked, byToken.Status);
        Assert.Equal(DurableResourceLeaseObligationStatus.ReviewMarked, marked.Status);
        Assert.Equal(lease.ProtectionToken, marked.ProtectionToken);
        await AssertPool(second, Press, 1, 1, 0, 0, ct);
        await AssertPool(second, Crane, 1, 1, 0, 0, ct);
        var confirmation = await Recovery(second).ConfirmProtectedWorkStoppedAsync(marked.ProtectionToken,
            StopConfirmationId.Create("still-live"), ct);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.NotConfirmable, confirmation);
        await Signal(second, remote, "mixed-review", ct);
        Assert.Equal(1, await remote.WaitForOutputAsync(ct));
    }

    [Fact]
    [Trait("KnownIssue", "77")]
    public async Task SequentialLeaseScopesUseDistinctTokensAndReleaseBeforeUnprotectedStep()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work)
            .AcquireResources(s => Select(s.Value), scope => scope.Then<ProtectedPost>())
            .Then<UnprotectedPost>()
            .AcquireResources(s => Select(s.Value), scope => scope.Then<ProtectedPost>())
            .End(s => s.Value.Visits).Build();
        await using var cluster = new RecoveryWorkers<Work, int>(database, definition, Configure(journal), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var job = await cluster.StartAsync(first, new("two-machines", 1, 1), "two-machines", ct);
        var remote = await cluster.ReopenAsync(second, job.InstanceId, ct);
        using (var observation = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            observation.CancelAfter(TimeSpan.FromSeconds(15));
            try { Assert.Equal(2, await remote.WaitForOutputAsync(observation.Token)); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                var leases = await Leases(second, ct);
                var pools = await Management(second).ListAsync(ct);
                var snapshot = await remote.GetSnapshotAsync(ct);
                Assert.Fail($"State={snapshot.Status}; failure={snapshot.Failure?.Code}; leases={string.Join(",", leases.Select(lease => $"{lease.Status}:{lease.Tickets.Count}"))}; pools={string.Join(",", pools)}; posts={journal.Posts.Count}.");
            }
        }
        Assert.Equal(2, journal.Posts.Select(post => post.Token).Distinct().Count());
        Assert.Equal(2, journal.Posts.Select(post => post.Operation).Distinct().Count());
        Assert.Single(journal.Unprotected.Distinct());
        await AssertPool(second, Press, 1, 0, 0, 0, ct);
        await AssertPool(second, Crane, 1, 0, 0, 0, ct);
        Assert.Empty(await Leases(second, ct));
        foreach (var token in journal.Posts.Select(post => post.Token).Distinct())
            Assert.Equal(ProtectedWorkStopConfirmationStatus.TokenNotFound,
                await Recovery(second).ConfirmProtectedWorkStoppedAsync(token, StopConfirmationId.Create(Guid.NewGuid().ToString("N")), ct));
    }

    [Fact]
    public async Task ConcurrentResizeReplayReturnsOriginalReceiptAndConflictingPoolDoesNotMutate()
    {
        using var budget = Budget();
        var ct = budget.Token;
        await using var cluster = new RecoveryWorkers<Work, int>(database, WaitingDefinition(), Configure(new Journal()), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var third = await cluster.AddAsync(ct);
        var operation = ResourcePoolOperationId.Create("shared-resize");
        var hosts = new[] { first, second, third };
        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(i =>
            Management(hosts[i % 3]).ResizeAsync(Press, 3, operation, ct).AsTask()));
        var applied = Assert.IsType<DurableResourcePoolResizeResult.Applied>(results[0]);
        Assert.All(results, result => Assert.Equal(applied, result));
        var conflict = Assert.IsType<DurableResourcePoolResizeResult.Conflict>(
            await Management(third).ResizeAsync(Crane, 4, operation, ct));
        Assert.Equal(Press, conflict.RecordedPool);
        Assert.Equal(Crane, conflict.AttemptedPool);
        await AssertPool(first, Crane, 1, 0, 0, 0, ct);
        await AssertPool(second, Press, 3, 0, 0, 0, ct);
        await Management(first).ResizeAsync(Press, 4, ResourcePoolOperationId.Create("later-resize"), ct);
        Assert.Equal(applied, await Management(second).ResizeAsync(Press, 3, operation, ct));
    }

    [Fact]
    [Trait("KnownIssue", "133")]
    public async Task WholeWorkflowDeadlineCancelsImpossibleQueuedDemandBeforeResize()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work).CompleteWithin(TimeSpan.FromSeconds(3))
            .AcquireResources(s => Select(s.Value), scope => scope.Then<ProtectedPost>())
            .End(s => s.Value.Visits).Build();
        await using var cluster = new RecoveryWorkers<Work, int>(database, definition, Configure(journal), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var job = await cluster.StartAsync(first, new("expired-demand", 2, 1), "expired-demand", ct);
        var queued = await Queued(second, job.InstanceId, ct);
        var remote = await cluster.ReopenAsync(second, job.InstanceId, ct);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, (await Terminal(remote, ct)).Status);
        await AssertPool(second, Press, 1, 0, 0, 0, ct);
        await AssertPool(second, Crane, 1, 0, 0, 0, ct);
        var remaining = (await Leases(second, ct)).SingleOrDefault(lease => lease.ProtectionToken.Equals(queued.ProtectionToken));
        Assert.True(remaining is null, $"TimedOut workflow retained an outstanding {remaining?.Status} obligation after both pool queue counts reached zero.");
        await Management(second).ResizeAsync(Press, 2, ResourcePoolOperationId.Create("after-timeout"), ct);
        await AssertPool(first, Press, 2, 0, 0, 0, ct);
        var replacement = await cluster.StartAsync(second, new("replacement-demand", 2, 1), "replacement-demand", ct);
        Assert.Equal(1, await replacement.WaitForOutputAsync(ct));
        Assert.DoesNotContain(journal.Posts, post => post.Reference == "expired-demand");
    }

    [Fact]
    public async Task WaitTimeoutBeforeAnyProtectedStepReleasesMultiPoolLeaseForNextOrder()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work)
            .AcquireResources(s => Select(s.Value), scope => scope
                .Wait(Ready, s => CorrelationId.Create(s.Value.Reference), TimeSpan.FromSeconds(3))
                .Then<ProtectedPost>())
            .End(s => s.Value.Visits).Build();
        await using var cluster = new RecoveryWorkers<Work, int>(database, definition, Configure(journal), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var abandoned = await cluster.StartAsync(first, new("awaiting-permit", 1, 1), "awaiting-permit", ct);
        var held = await Held(second, abandoned.InstanceId, ct);
        var successor = await cluster.StartAsync(second, new("next-permit", 1, 1), "next-permit", ct);
        await Queued(first, successor.InstanceId, ct);
        var terminal = await Terminal(abandoned, ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, terminal.Status);
        Assert.Empty(journal.Posts);
        var old = await Diagnostics(second).GetAsync(held.ProtectionToken, ct);
        var pool = await Management(second).GetAsync(Press, ct);
        Assert.True(old is null or { Status: DurableResourceLeaseObligationStatus.Released },
            $"A wait-only scope ended {terminal.Status}, but its lease remains {old?.Status}, reserved={pool.ReservedUnits}, queued={pool.QueuedRequestCount}.");
        await Held(first, successor.InstanceId, ct);
        await Signal(first, successor, "next-permit", ct);
        Assert.Equal(1, await successor.WaitForOutputAsync(ct));
    }

    [Fact]
    public async Task LeaseLoopReentersSameAuthoredScopeWithFreshProtectionAndOperationIds()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work)
            .While(s => s.Value.Visits < 4,
                loop => loop.AcquireResources(s => Select(s.Value), scope => scope
                    .Wait(Ready, s => CorrelationId.Create($"{s.Value.Reference}-{s.Value.Visits}"))
                    .Then<ProtectedPost>()))
            .End(s => s.Value.Visits).Build();
        await using var cluster = new RecoveryWorkers<Work, int>(database, definition, Configure(journal), Pools());
        var worker = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(worker, new("four-pallets", 1, 1), "four-pallets", ct);
        var tokens = new List<LeaseProtectionToken>();
        for (var i = 0; i < 4; i++)
        {
            var correlation = $"four-pallets-{i}";
            while (!(await instance.GetSnapshotAsync(ct)).ActiveWaits.Any(wait => wait.CorrelationId?.Value == correlation))
                await Task.Delay(TimeSpan.FromMilliseconds(40), TimeProvider.System, ct);
            var lease = await Held(peer, instance.InstanceId, ct);
            tokens.Add(lease.ProtectionToken);
            if (i == 1)
            {
                await cluster.RemoveAsync(worker);
                worker = await cluster.AddAsync(ct);
                instance = await cluster.ReopenAsync(worker, instance.InstanceId, ct);
            }
            await Signal(peer, instance, correlation, ct);
        }
        Assert.Equal(4, await instance.WaitForOutputAsync(ct));
        Assert.Equal(4, tokens.Distinct().Count());
        Assert.Equal(4, journal.Posts.Select(post => post.Operation).Distinct().Count());
        Assert.Equal(tokens, journal.Posts.Select(post => post.Token).Distinct());
        await AssertPool(peer, Press, 1, 0, 0, 0, ct);
        await AssertPool(peer, Crane, 1, 0, 0, 0, ct);
    }

    public sealed class DynamicPermitWait : IStep<Work>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Work> context, CancellationToken token)
        {
            if (context.ResourceLease is null) throw new InvalidOperationException("The dynamic permit requires a lease.");
            return ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent(Ready,
                CorrelationId.Create(context.State.Reference)));
        }
    }

    [Fact]
    public async Task DynamicWaitInsideLeaseKeepsExactTicketAcrossWorkerReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work)
            .AcquireResources(s => Select(s.Value), scope => scope.Then<DynamicPermitWait>().Then<ProtectedPost>())
            .End(s => s.Value.Visits).Build();
        await using var cluster = new RecoveryWorkers<Work, int>(database, definition, services =>
        {
            Configure(journal)(services);
            services.AddTransient<DynamicPermitWait>();
        }, Pools());
        var first = await cluster.AddAsync(ct);
        var order = await cluster.StartAsync(first, new("dynamic-permit", 1, 1), "dynamic-permit", ct);
        var original = await Held(first, order.InstanceId, ct);
        Assert.Equal(2, original.Tickets.Count);
        await cluster.RemoveAsync(first);
        var replacement = await cluster.AddAsync(ct);
        var held = await Held(replacement, order.InstanceId, ct);
        Assert.Equal(original.ProtectionToken, held.ProtectionToken);
        Assert.Equal(original.Tickets, held.Tickets);
        var remote = await cluster.ReopenAsync(replacement, order.InstanceId, ct);
        await Signal(replacement, remote, "dynamic-permit", ct);
        Assert.Equal(1, await remote.WaitForOutputAsync(ct));
        Assert.All(journal.Posts, post => Assert.Equal(original.ProtectionToken, post.Token));
        await AssertPool(replacement, Crane, 1, 0, 0, 0, ct);
    }

    [Fact]
    public async Task BlockedLeaseInOneParallelBranchDoesNotPreventUnprotectedSiblingProgress()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work)
            .Parallel<int>(parallel => parallel
                .Branch<Work>(AuthoredBranchId.Create("machine"), s => s.Value,
                    branch => branch.AcquireResources(s => Select(s.Value), scope =>
                        scope.Then<ProtectedPost>()).Return(s => s.Value.Visits))
                .Branch<Work>(AuthoredBranchId.Create("paperwork"), s => s.Value,
                    branch => branch.Then<UnprotectedPost>().Return(_ => 1)))
            .WhenAll((state, outputs) => state.Value with { Visits = outputs.Sum(output => output.Result) })
            .End(s => s.Value.Visits).Build();
        await using var cluster = new RecoveryWorkers<Work, int>(database, definition, Configure(journal), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, new("large-load", 2, 1), "large-load", ct);
        var waiting = await Queued(second, instance.InstanceId, ct);
        Assert.Empty(waiting.Tickets);
        var until = DateTimeOffset.UtcNow.AddSeconds(4);
        while (journal.Unprotected.IsEmpty && DateTimeOffset.UtcNow < until)
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
        Assert.Contains("large-load", journal.Unprotected);
        Assert.Empty(journal.Posts);
        await Management(second).ResizeAsync(Press, 2, ResourcePoolOperationId.Create("parallel-resize"), ct);
        Assert.Equal(2, await instance.WaitForOutputAsync(ct));
        await AssertPool(second, Press, 2, 0, 0, 0, ct);
        await AssertPool(second, Crane, 1, 0, 0, 0, ct);
    }

    [Fact]
    public async Task ParallelWaitTimeoutReleasesOnlyItsLeaseAndStillJoinsOtherProtectedSupplier()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work)
            .Parallel<int>(parallel => parallel
                .Branch<Work>(AuthoredBranchId.Create("press"), s => s.Value with { Reference = "missed", CraneUnits = 0 },
                    branch => branch.AcquireResources(s => Select(s.Value), scope => scope
                        .Wait(Ready, s => CorrelationId.Create(s.Value.Reference), TimeSpan.FromSeconds(3))
                        .Then<ProtectedPost>()).Return(s => s.Value.Visits))
                .Branch<Work>(AuthoredBranchId.Create("crane"), s => s.Value with { Reference = "available", PressUnits = 0 },
                    branch => branch.AcquireResources(s => Select(s.Value), scope => scope
                        .Wait(Ready, s => CorrelationId.Create(s.Value.Reference))
                        .Then<ProtectedPost>()).Return(s => s.Value.Visits)))
            .WhenAllOutcomes((state, outputs) => state.Value with
            {
                Visits = outputs.OfType<BranchOutcome<int>.Succeeded>().Sum(value => value.Result) +
                    outputs.OfType<BranchOutcome<int>.Failed>().Count(value => value.Failure.Code == "WF-WAIT-TIMEOUT") * 100
            })
            .End(s => s.Value.Visits).Build();
        await using var cluster = new RecoveryWorkers<Work, int>(database, definition, Configure(journal), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, new("parallel-order", 1, 1), "parallel-order", ct);
        var until = DateTimeOffset.UtcNow.AddSeconds(8);
        while ((await instance.GetSnapshotAsync(ct)).ActiveWaits.Count != 2 && DateTimeOffset.UtcNow < until)
            await Task.Delay(TimeSpan.FromMilliseconds(40), TimeProvider.System, ct);
        var both = (await Leases(second, ct)).Where(lease => lease.InstanceId.Equals(instance.InstanceId)).ToArray();
        Assert.Equal(2, both.Length);
        var crane = Assert.Single(both, lease => lease.Tickets.Any(t => t.Pool.Equals(Crane)));
        until = DateTimeOffset.UtcNow.AddSeconds(9);
        while ((await Management(second).GetAsync(Press, ct)).ReservedUnits != 0 && DateTimeOffset.UtcNow < until)
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
        await AssertPool(second, Press, 1, 0, 0, 0, ct);
        await AssertPool(second, Crane, 1, 1, 0, 0, ct);
        var stillHeld = await Diagnostics(second).GetAsync(crane.ProtectionToken, ct);
        Assert.NotNull(stillHeld);
        Assert.Equal(DurableResourceLeaseObligationStatus.Held, stillHeld.Status);
        Assert.Empty(journal.Posts);
        await Signal(second, instance, "available", ct);
        Assert.Equal(101, await instance.WaitForOutputAsync(ct));
        await AssertPool(first, Crane, 1, 0, 0, 0, ct);
    }

    [Fact]
    public async Task GovernanceHistoryAcrossStorageAnchorBoundariesReplaysExactResizeReceiptsAfterRestart()
    {
        using var budget = Budget();
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = budget.Token;
        await using var cluster = new RecoveryWorkers<Work, int>(database, WaitingDefinition(), Configure(new Journal()), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var third = await cluster.AddAsync(ct);
        var hosts = new[] { first, second, third };
        var receipts = new List<DurableResourcePoolResizeResult.Applied>();
        for (var i = 0; i < 130; i++)
        {
            var pool = i % 2 == 0 ? Press : Crane;
            var capacity = i % 11 + 1;
            var operation = ResourcePoolOperationId.Create($"history-{i}");
            receipts.Add(Assert.IsType<DurableResourcePoolResizeResult.Applied>(
                await Management(hosts[i % 3]).ResizeAsync(pool, capacity, operation, ct)));
        }
        await cluster.RemoveAsync(first);
        await cluster.RemoveAsync(second);
        await cluster.RemoveAsync(third);
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        foreach (var pool in new[] { Press, Crane })
        {
            var current = receipts.Last(receipt => receipt.Pool.Equals(pool)).Capacity;
            await AssertPool(replacement, pool, current, 0, 0, 0, ct);
        }
        foreach (var receipt in receipts.Where((_, i) => i % 11 == 0 || i is 62 or 63 or 64 or 126 or 127 or 128 or 129))
            Assert.Equal(receipt, await Management(peer).ResizeAsync(receipt.Pool, receipt.Capacity, receipt.OperationId, ct));
    }

    [Fact]
    [Trait("KnownIssue", "133")]
    public async Task QueuedLeaseDeadlineCannotPublishTimedOutWhileQueueCancellationAppendIsBlocked()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work).CompleteWithin(TimeSpan.FromSeconds(5))
            .AcquireResources(s => Select(s.Value), scope => scope.Then<ProtectedPost>())
            .End(s => s.Value.Visits).Build();
        await using var cluster = new RecoveryWorkers<Work, int>(database, definition, Configure(journal), Pools());
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var job = await cluster.StartAsync(first, new("queued-deadline", 2, 1), "queued-deadline", ct);
        var queued = await QueuedInPools(second, job, 1, ct, Press, Crane);
        Assert.Empty(queued.Tickets);
        await AssertPool(second, Press, 1, 0, 0, 1, ct);
        await AssertPool(second, Crane, 1, 0, 0, 1, ct);
        var remote = await cluster.ReopenAsync(second, job.InstanceId, ct);

        WorkflowInstanceSnapshot? premature = null;
        await using var connection = await database.Data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            // The lock permits reads but delays the serialized queue-cancellation append.
            await using var hold = new Npgsql.NpgsqlCommand(
                "LOCK TABLE orcacore_resource_governance_records IN SHARE MODE", connection, transaction);
            await hold.ExecuteNonQueryAsync(ct);
            var until = DateTimeOffset.UtcNow.AddSeconds(8);
            while (DateTimeOffset.UtcNow < until)
            {
                var snapshot = await remote.GetSnapshotAsync(ct);
                if (snapshot.CompletedAt is not null)
                {
                    premature = snapshot;
                    await AssertPool(second, Press, 1, 0, 0, 1, ct);
                    await AssertPool(second, Crane, 1, 0, 0, 1, ct);
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
            }
        }
        finally { await transaction.RollbackAsync(CancellationToken.None); }

        Assert.Equal(WorkflowInstanceStatus.TimedOut, (await Terminal(remote, ct)).Status);
        Assert.Empty(journal.Posts);
        Assert.True(premature is null,
            $"Queued order published {premature?.Status} while both pools still counted its cancelled demand and the queue-cancellation append was blocked.");
    }
}
