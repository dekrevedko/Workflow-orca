using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class DeadlineRecoveryExamples(JobDatabase database) : IClassFixture<JobDatabase>
{
    private static readonly WorkflowEventContract<int> Approval =
        WorkflowEventContract<int>.Create(EventName.Create("approval-amount"), EventContractVersion.Initial);

    public sealed record Order(string Number, int Period = 1, int Total = 0, string? Error = null);

    public sealed class Journal
    {
        public ConcurrentQueue<(string Order, string Operation, int? Amount, DateTimeOffset At)> Posts { get; } = new();
    }

    public sealed class PostApproval(Journal journal) : IStep<Order>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Order> context, CancellationToken token)
        {
            var amount = context.ResumedEvent?.GetPayload(Approval);
            journal.Posts.Enqueue((context.State.Number, context.Execution.OperationId.Value, amount, DateTimeOffset.UtcNow));
            context.ReplaceState(context.State with
            {
                Total = context.State.Total + (amount ?? 1),
                Period = context.State.Period + 1
            });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static Action<IServiceCollection> Configure(Journal journal) => services =>
    {
        services.AddSingleton(journal);
        services.AddTransient<PostApproval>();
    };

    private static CancellationTokenSource Budget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(35));
        return budget;
    }

    private static async Task<WorkflowInstanceSnapshot> Observe(WorkflowInstanceHandle instance,
        Func<WorkflowInstanceSnapshot, bool> predicate, CancellationToken token)
    {
        while (true)
        {
            var snapshot = await instance.GetSnapshotAsync(token);
            if (predicate(snapshot) || snapshot.CompletedAt is not null) return snapshot;
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
        }
    }

    private static async Task Approve(IHost host, InstanceId instance, string reference, int amount, CancellationToken token)
    {
        var ingress = host.Services.GetRequiredService<IWorkflowEventIngress>();
        var result = await ingress.AcceptAsync(WorkflowInboundEvent<int>.Create(Approval,
            EventId.Create(Guid.NewGuid().ToString("N")), CorrelationId.Create(reference), null,
            DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(instance), amount), token);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(result);
    }

    [Fact]
    public async Task OfflineScheduledRenewalBacklogCompletesEachAccountOnce()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(number => new Order(number))
            .Delay(TimeSpan.FromSeconds(5))
            .Then<PostApproval>()
            .End(s => s.Value.Total).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var renewals = new List<WorkflowInstanceHandle<int>>();
        for (var i = 0; i < 32; i++)
            renewals.Add(await cluster.StartAsync(first, $"renewal-{i}", $"renewal-{i}", ct));
        await cluster.RemoveAsync(first);
        await Task.Delay(TimeSpan.FromSeconds(5.2), TimeProvider.System, ct);
        Assert.Empty(journal.Posts);
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var outputs = await Task.WhenAll(renewals.Select(async (handle, i) =>
            await (await cluster.ReopenAsync(i % 2 == 0 ? replacement : peer, handle.InstanceId, ct)).WaitForOutputAsync(ct)));
        Assert.All(outputs, result => Assert.Equal(1, result));
        Assert.Equal(32, journal.Posts.Select(post => post.Order).Distinct().Count());
        Assert.Equal(32, journal.Posts.Select(post => post.Operation).Distinct().Count());
    }

    [Fact]
    public async Task DelayedApprovedOrderRetainsEnvelopeAfterWorkerReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(number => new Order(number))
            .Wait(Approval, s => CorrelationId.Create(s.Value.Number))
            .Delay(TimeSpan.FromSeconds(3))
            .Then<PostApproval>()
            .End(s => s.Value.Total).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "delayed-order", "delayed-order", ct);
        await Approve(first, instance.InstanceId, "delayed-order", 4200, ct);
        await Observe(instance, s => s.Status == WorkflowInstanceStatus.Waiting && s.ActiveWaits.Count == 0, ct);
        await cluster.RemoveAsync(first);
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var resumed = await cluster.ReopenAsync(peer, instance.InstanceId, ct);
        Assert.Equal(4200, await resumed.WaitForOutputAsync(ct));
        Assert.All(journal.Posts, post => Assert.Equal(4200, post.Amount));
        Assert.Single(journal.Posts.Select(post => post.Operation).Distinct());
    }

    [Fact]
    public async Task OfflineWorkflowDeadlineWinsOverLaterRenewalTimer()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(number => new Order(number))
            .CompleteWithin(TimeSpan.FromSeconds(2))
            .Delay(TimeSpan.FromSeconds(4))
            .Then<PostApproval>()
            .End(s => s.Value.Total).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "expired-renewal", "expired-renewal", ct);
        await cluster.RemoveAsync(first);
        await Task.Delay(TimeSpan.FromSeconds(4.2), TimeProvider.System, ct);
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var remote = await cluster.ReopenAsync(peer, instance.InstanceId, ct);
        var snapshot = await Observe(remote, _ => false, ct);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, snapshot.Status);
        Assert.Empty(journal.Posts);
        Assert.Empty(snapshot.ActiveWaits);
    }

    [Fact(Skip = KnownContractGaps.Issue + "101", SkipUnless = nameof(KnownContractGaps.Enabled), SkipType = typeof(KnownContractGaps))]
    public async Task RollingBillingGenerationKeepsOriginalAbsoluteDeadline()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var limit = TimeSpan.FromSeconds(5);
        var definition = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(number => new Order(number))
            .CompleteWithin(limit)
            .Wait(Approval, s => CorrelationId.Create($"{s.Value.Number}-{s.Value.Period}"))
            .Then<PostApproval>()
            .ContinueAsNew(s => s.Value).Build();
        using var first = BuildWorker();
        await first.StartAsync(ct);
        var firstHandle = first.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var instance = (await firstHandle.StartOrGetAsync("rolling", StartIdempotencyKey.Create("rolling"), ct)).GetHandleOrThrow();
        var started = (await instance.GetSnapshotAsync(ct)).StartedAt;
        await Task.Delay(TimeSpan.FromSeconds(2), TimeProvider.System, ct);
        await Approve(first, instance.InstanceId, "rolling-1", 100, ct);
        var next = await Observe(instance, s => s.ActiveWaits.Any(w => w.CorrelationId?.Value == "rolling-2"), ct);
        Assert.Contains(next.ActiveWaits, w => w.CorrelationId?.Value == "rolling-2");
        await first.StopAsync(ct);
        using var second = BuildWorker();
        await second.StartAsync(ct);
        var remote = await second.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(definition.Reference).GetInstanceAsync(instance.InstanceId, ct);

        IHost BuildWorker()
        {
            var builder = database.Builder();
            Configure(journal)(builder.Services);
            builder.Services.AddOrcaCoreDurableEngine(new OrcaCore.Hosting.DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create("recovery-examples"), Pools = [] }
            }).AddWorkflow(definition);
            return builder.Build();
        }

        await Task.Delay(TimeSpan.FromSeconds(7), TimeProvider.System, ct);
        var completed = await remote.GetSnapshotAsync(ct);
        await second.StopAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.TimedOut, completed.Status);
        Assert.InRange(completed.CompletedAt!.Value - started, limit, limit + TimeSpan.FromSeconds(2));
        Assert.Single(journal.Posts.Select(post => post.Operation).Distinct());
    }

    [Fact]
    public async Task IndependentSupplierApprovalsInReverseOrderRetainAuthoredBranchOrder()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(number => new Order(number))
            .Parallel<int>(parallel => parallel
                .Branch<Order>(AuthoredBranchId.Create("primary"), s => new Order(s.Value.Number + "-primary"),
                    b => b.Wait(Approval, s => CorrelationId.Create(s.Value.Number))
                        .Then<PostApproval>().Return(s => s.Value.Total))
                .Branch<Order>(AuthoredBranchId.Create("secondary"), s => new Order(s.Value.Number + "-secondary"),
                    b => b.Wait(Approval, s => CorrelationId.Create(s.Value.Number))
                        .Then<PostApproval>().Return(s => s.Value.Total)))
            .WhenAll((order, results) => order.Value with { Total = results.First().Result * 1000 + results.Last().Result })
            .End(s => s.Value.Total).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "suppliers", "suppliers", ct);
        var waiting = await Observe(instance, s => s.ActiveWaits.Count == 2, ct);
        Assert.Equal(2, waiting.ActiveWaits.Count);
        await Approve(second, instance.InstanceId, "suppliers-secondary", 21, ct);
        await Approve(first, instance.InstanceId, "suppliers-primary", 13, ct);
        Assert.Equal(13021, await instance.WaitForOutputAsync(ct));
        Assert.Equal(2, journal.Posts.Select(post => post.Operation).Distinct().Count());
    }

    [Fact]
    public async Task SupplierWaitTimeoutProducesOwnedFailureWhileOtherSupplierSettles()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(number => new Order(number))
            .Parallel<int>(parallel => parallel
                .Branch<Order>(AuthoredBranchId.Create("unavailable"), s => new Order(s.Value.Number + "-slow"),
                    b => b.Wait(Approval, s => CorrelationId.Create(s.Value.Number), TimeSpan.FromSeconds(2))
                        .Then<PostApproval>().Return(s => s.Value.Total))
                .Branch<Order>(AuthoredBranchId.Create("available"), s => new Order(s.Value.Number + "-fast"),
                    b => b.Wait(Approval, s => CorrelationId.Create(s.Value.Number))
                        .Then<PostApproval>().Return(s => s.Value.Total)))
            .WhenAllOutcomes((order, outcomes) => order.Value with
            {
                Total = outcomes.OfType<BranchOutcome<int>.Succeeded>().Single().Result,
                Error = outcomes.OfType<BranchOutcome<int>.Failed>().Single().Failure.Code
            })
            .End(s => s.Value).Build();
        await using var cluster = new RecoveryWorkers<string, Order>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "suppliers-timeout", "suppliers-timeout", ct);
        Assert.Equal(2, (await Observe(instance, s => s.ActiveWaits.Count == 2, ct)).ActiveWaits.Count);
        await Approve(second, instance.InstanceId, "suppliers-timeout-fast", 54, ct);
        await cluster.RemoveAsync(first);
        var remote = await cluster.ReopenAsync(second, instance.InstanceId, ct);
        var result = await remote.WaitForOutputAsync(ct);
        Assert.Equal(54, result.Total);
        Assert.Equal("WF-WAIT-TIMEOUT", result.Error);
        Assert.Single(journal.Posts.Select(post => post.Operation).Distinct());
    }

    [Fact]
    public async Task CancelledShipmentDoesNotPostWhenItsPendingDelayExpires()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(number => new Order(number))
            .Delay(TimeSpan.FromSeconds(3))
            .Then<PostApproval>()
            .End(s => s.Value.Total).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "cancel-shipment", "cancel-shipment", ct);
        var remote = await cluster.ReopenAsync(second, instance.InstanceId, ct);
        await remote.RequestCancellationAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await Observe(remote, _ => false, ct)).Status);
        await cluster.RemoveAsync(first);
        var replacement = await cluster.AddAsync(ct);
        await Task.Delay(TimeSpan.FromSeconds(3.5), TimeProvider.System, ct);
        var recovered = await cluster.ReopenAsync(replacement, instance.InstanceId, ct);
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await recovered.GetSnapshotAsync(ct)).Status);
        Assert.Empty(journal.Posts);
    }

    [Fact(Skip = KnownContractGaps.Issue + "115", SkipUnless = nameof(KnownContractGaps.Enabled), SkipType = typeof(KnownContractGaps))]
    public async Task GracefulTimerWorkerShutdownMakesUnenteredRenewalTimersAvailable()
    {
        using var budget = Budget();
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var ct = budget.Token;
        var journal = new Journal();
        var definition = Workflow.Durable<Order>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(number => new Order(number))
            .Delay(TimeSpan.FromSeconds(5))
            .Then<PostApproval>()
            .End(s => s.Value.Total).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var renewals = new List<WorkflowInstanceHandle<int>>();
        for (var i = 0; i < 12; i++)
            renewals.Add(await cluster.StartAsync(first, $"handoff-renewal-{i}", $"handoff-renewal-{i}", ct));
        await cluster.RemoveAsync(first);
        await Task.Delay(TimeSpan.FromSeconds(5.2), TimeProvider.System, ct);
        var ids = renewals.Select(instance => instance.InstanceId.Value).ToArray();

        // A real database write lock represents a temporarily unavailable event journal.
        // Timer claims use another table and can complete while this lock blocks processing.
        await using var connection = await database.Data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var hold = new Npgsql.NpgsqlCommand("LOCK TABLE orcacore_events IN SHARE MODE", connection, transaction))
            await hold.ExecuteNonQueryAsync(ct);

        var blocked = await cluster.AddAsync(ct);
        long claimed;
        try
        {
            // All timers are due before this worker starts, so it claims one batch.
            while (await Claimed() < renewals.Count)
                await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
            await cluster.RemoveAsync(blocked);
            claimed = await Claimed();
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }

        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, ct);
        var completed = 0;
        for (var i = 0; i < renewals.Count; i++)
        {
            var remote = await cluster.ReopenAsync(i % 2 == 0 ? replacement : peer, renewals[i].InstanceId, ct);
            if ((await remote.GetSnapshotAsync(ct)).Status == WorkflowInstanceStatus.Completed) completed++;
        }

        Assert.True(claimed == 0 && completed == renewals.Count,
            $"Timers remaining claimed after graceful stop: {claimed}; completed after replacement: {completed}/{renewals.Count}.");

        async Task<long> Claimed()
        {
            await using var query = database.Data.CreateCommand(
                "SELECT count(*) FROM orcacore_timers WHERE instance_id=ANY($1) AND claimed");
            query.Parameters.AddWithValue(ids);
            return (long)(await query.ExecuteScalarAsync(ct))!;
        }
    }
}
