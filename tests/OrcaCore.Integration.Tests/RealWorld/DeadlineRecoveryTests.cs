using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class DeadlineRecoveryTests(JobDatabase database) : IClassFixture<JobDatabase>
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineScheduledRenewalBacklogCompletesEachAccountOnce(bool firstPairRunsLive)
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
        var prefix = firstPairRunsLive ? "live-renewal" : "renewal";
        var accounts = Enumerable.Range(0, 32).Select(i => $"{prefix}-{i}").ToArray();
        var renewals = new List<WorkflowInstanceHandle<int>>();
        if (firstPairRunsLive)
        {
            // Independent renewals can finish while the producer is still submitting the batch.
            foreach (var account in accounts.Take(2))
                renewals.Add(await cluster.StartAsync(first, account, account, ct));
            foreach (var renewal in renewals) Assert.Equal(1, await renewal.WaitForOutputAsync(ct));
        }

        var completed = accounts[..renewals.Count];
        renewals.AddRange(await StageBacklogAsync(cluster, first, accounts[renewals.Count..],
            slowProducer: !firstPairRunsLive, ct));
        Assert.Equal(completed, journal.Posts.Select(post => post.Order).Order(StringComparer.Ordinal));
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var outputs = await Task.WhenAll(renewals.Select(async (handle, i) =>
            await (await cluster.ReopenAsync(i % 2 == 0 ? replacement : peer, handle.InstanceId, ct)).WaitForOutputAsync(ct)));
        Assert.All(outputs, result => Assert.Equal(1, result));
        Assert.Equal(32, journal.Posts.Count);
        Assert.Equal(accounts.Order(StringComparer.Ordinal), journal.Posts.Select(post => post.Order).Order(StringComparer.Ordinal));
        Assert.Equal(32, journal.Posts.Select(post => post.Operation).Distinct().Count());
    }

    private async Task<List<WorkflowInstanceHandle<int>>> StageBacklogAsync(
        RecoveryWorkers<string, int> cluster, IHost producer, string[] accounts, bool slowProducer, CancellationToken ct)
    {
        // Hold only this producer's provider clock. Replacement workers use normal PostgreSQL time.
        ProviderCertification.OutcomeProviderClock.Set(producer.Services.GetRequiredService<IWorkflowEventStore>(),
            DateTimeOffset.UtcNow);
        var pending = new List<WorkflowInstanceHandle<int>>();
        foreach (var account in accounts)
        {
            pending.Add(await cluster.StartAsync(producer, account, account, ct));
            // Force the original race by letting the first two deadlines pass during setup.
            if (slowProducer && pending.Count == 2) await ObserveTimersAsync(pending, requireDue: true, ct);
        }

        await ObserveTimersAsync(pending, requireDue: false, ct);
        await cluster.RemoveAsync(producer);
        await ObserveTimersAsync(pending, requireDue: true, ct);
        return pending;
    }

    private async Task ObserveTimersAsync(List<WorkflowInstanceHandle<int>> pending, bool requireDue, CancellationToken ct)
    {
        var ids = pending.Select(handle => handle.InstanceId.Value).ToArray();
        await using var query = database.Data.CreateCommand("""
            SELECT count(*), count(DISTINCT instance_id), count(*) FILTER (WHERE claimed),
                   max(fire_at) - statement_timestamp()
            FROM orcacore_timers WHERE instance_id = ANY($1)
            """);
        query.Parameters.AddWithValue(ids);
        while (true)
        {
            var delay = TimeSpan.FromMilliseconds(25);
            await using (var rows = await query.ExecuteReaderAsync(ct))
            {
                Assert.True(await rows.ReadAsync(ct));
                Assert.Equal(0L, rows.GetInt64(2));
                Assert.Equal(rows.GetInt64(0), rows.GetInt64(1));
                if (rows.GetInt64(0) == ids.Length)
                {
                    if (!requireDue) return;
                    delay = rows.GetTimeSpan(3);
                    if (delay <= TimeSpan.Zero) return;
                }
            }
            await Task.Delay(delay, TimeProvider.System, ct);
        }
    }

    [Fact]
    [Trait("AC", "DR-AC-019")]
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

    [Fact]
    [Trait("KnownIssue", "101")]
    [Trait("AC", "DR-AC-033")]
    public async Task RollingBillingGenerationKeepsOriginalAbsoluteDeadline()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal();
        // Leave room for a cold host and rollover. Prove preservation from
        // the durable timer itself, independently of the setup duration.
        var limit = TimeSpan.FromSeconds(15);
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
        var initial = await Observe(instance, s => s.ActiveWaits.Any(w => w.CorrelationId?.Value == "rolling-1"), ct);
        Assert.Contains(initial.ActiveWaits, w => w.CorrelationId?.Value == "rolling-1");
        var started = initial.StartedAt;
        var deadline = await ReadDeadlineAsync(0);
        // PostgreSQL stores microseconds. Compare the two persisted times exactly.
        Assert.InRange((deadline.FireAt - (started + limit)).Duration(), TimeSpan.Zero, TimeSpan.FromMicroseconds(1));
        await Approve(first, instance.InstanceId, "rolling-1", 100, ct);
        var next = await Observe(instance, s => s.ActiveWaits.Any(w => w.CorrelationId?.Value == "rolling-2"), ct);
        Assert.Contains(next.ActiveWaits, w => w.CorrelationId?.Value == "rolling-2");
        await first.StopAsync(ct);
        Assert.Equal(deadline, await ReadDeadlineAsync(1));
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

        async Task<(Guid Id, DateTimeOffset FireAt)> ReadDeadlineAsync(int generation)
        {
            await using var query = database.Data.CreateCommand("""
                select t.timer_id, t.fire_at, c.continue_as_new_generation
                from orcacore_timers t join orcacore_checkpoints c using (instance_id)
                where instance_id=$1 and t.wakeup_name='workflow-deadline'
                """);
            query.Parameters.AddWithValue(instance.InstanceId.Value);
            await using var row = await query.ExecuteReaderAsync(ct);
            Assert.True(await row.ReadAsync(ct), $"No deadline for generation {generation}.");
            Assert.Equal(generation, row.GetInt32(2));
            var result = (row.GetGuid(0), new DateTimeOffset(row.GetDateTime(1), TimeSpan.Zero));
            Assert.False(await row.ReadAsync(ct), "Duplicate instance deadline.");
            return result;
        }

        // Let the replacement expire the idle generation without any
        // workflow request. A delayed observer must still see the outcome.
        await using var progress = database.Data.CreateCommand("""
            select status from orcacore_checkpoints where instance_id=$1 and continue_as_new_generation=1
            """);
        progress.Parameters.AddWithValue(instance.InstanceId.Value);
        var untilDue = deadline.FireAt - DateTimeOffset.UtcNow;
        if (untilDue > TimeSpan.Zero) await Task.Delay(untilDue, TimeProvider.System, ct);
        while (await progress.ExecuteScalarAsync(ct) is not "TimedOut")
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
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
    [Trait("AC", "DR-AC-020")]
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

    [Fact]
    [Trait("KnownIssue", "115")]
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
        var accounts = Enumerable.Range(0, 12).Select(i => $"handoff-renewal-{i}").ToArray();
        var renewals = await StageBacklogAsync(cluster, first, accounts, slowProducer: false, ct);
        Assert.Empty(journal.Posts);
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
