using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class EphemeralSqlSettlementExamples : IAsyncLifetime
{
    private readonly JobDatabase database = new();
    private static readonly TransientPoolName Pool = TransientPoolName.Create("postgres-settlement");

    public ValueTask InitializeAsync() => database.InitializeAsync();
    public ValueTask DisposeAsync() => database.DisposeAsync();

    public sealed record Work(string Key, string Mode, int Applied = 0);

    public sealed class Journal(NpgsqlDataSource data)
    {
        public ConcurrentQueue<(string Key, string Operation, int Attempt)> Calls { get; } = new();
        public ConcurrentQueue<(bool QueryCancelled, bool AttemptCancelled)> QueryCancellations { get; } = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim SyncRelease { get; } = new(false);
        public TaskCompletionSource PhysicallyReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<StepResult> Run(StepContext<Work> context, CancellationToken token)
        {
            var work = context.State;
            var attempt = context.Execution.AttemptNumber;
            Calls.Enqueue((work.Key, context.Execution.OperationId.Value, attempt));
            if (work.Mode is "sync" or "sync-after-yield")
            {
                if (work.Mode == "sync-after-yield") await Task.Yield();
                // A real PostgreSQL transaction whose synchronous caller cannot observe the token.
                using var connection = data.OpenConnection();
                using var transaction = connection.BeginTransaction();
                using var receipt = new NpgsqlCommand(
                    "INSERT INTO job_receipt(batch,slice,operation) VALUES ($1,0,$2)", connection, transaction);
                receipt.Parameters.AddWithValue(work.Key);
                receipt.Parameters.AddWithValue(context.Execution.OperationId.Value);
                receipt.ExecuteNonQuery();
                Entered.TrySetResult();
                if (!SyncRelease.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("The synthetic synchronous SQL gate was not released.");
                transaction.Rollback();
                PhysicallyReturned.TrySetResult();
                context.ReplaceState(work with { Applied = -1 });
                return new StepResult.Completed();
            }

            await using var conn = await data.OpenConnectionAsync(token);
            await using var tx = await conn.BeginTransactionAsync(token);
            await using var insert = new NpgsqlCommand(
                "INSERT INTO job_receipt(batch,slice,operation) VALUES ($1,0,$2) ON CONFLICT DO NOTHING", conn, tx);
            insert.Parameters.AddWithValue(work.Key);
            insert.Parameters.AddWithValue(context.Execution.OperationId.Value);
            await insert.ExecuteNonQueryAsync(token);
            if (work.Mode is "gate" or "gate-retry" && attempt == 1)
            {
                Entered.TrySetResult();
                await Release.Task;
                await tx.RollbackAsync(CancellationToken.None);
                context.ReplaceState(work with { Applied = -1 });
                PhysicallyReturned.TrySetResult();
                return new StepResult.Completed();
            }
            if (work.Mode is "query-cancelled" or "translated-query-cancelled" && attempt == 1)
            {
                using var queryDeadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                await using var query = new NpgsqlCommand("SELECT pg_sleep(3)", conn, tx);
                try { await query.ExecuteNonQueryAsync(queryDeadline.Token); }
                catch (OperationCanceledException error)
                {
                    QueryCancellations.Enqueue((queryDeadline.IsCancellationRequested, token.IsCancellationRequested));
                    if (work.Mode == "translated-query-cancelled")
                        throw new TimeoutException("The application query deadline elapsed.", error);
                    throw;
                }
            }
            await tx.CommitAsync(token);
            context.ReplaceState(work with { Applied = 1 });
            return new StepResult.Completed();
        }
    }

    public sealed class PostSql(Journal journal) : IStep<Work>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Work> context, CancellationToken token) =>
            journal.Run(context, token);
    }

    private static CancellationTokenSource Budget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(35));
        return budget;
    }

    private static ServiceProvider Provider(Journal journal)
    {
        var services = new ServiceCollection();
        services.AddSingleton(journal).AddTransient<PostSql>();
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            TransientPools = [TransientPoolDefinition.Create(Pool, 1)]
        });
        return services.BuildServiceProvider();
    }

    private static EphemeralWorkflowDefinition<Work, int> Definition(bool timed, bool retry, bool pool)
    {
        var body = Workflow.Ephemeral<Work>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Work>(work => work).Delay(TimeSpan.FromMilliseconds(80)).Then<PostSql>();
        if (pool) body.WithTransientPool(Pool);
        if (timed) body.WithStepTimeout(TimeSpan.FromSeconds(1));
        if (retry) body.WithRetry(2);
        return body.End(s => s.Value.Applied).Build();
    }

    private static async Task<WorkflowInstanceHandle<int>> Start(IServiceProvider provider,
        EphemeralWorkflowDefinition<Work, int> definition, Work work, CancellationToken token)
    {
        var registry = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
        return (await registry.Register(definition).GetHandleOrThrow().StartOrGetAsync(
            work, StartIdempotencyKey.Create(work.Key), token)).GetHandleOrThrow();
    }

    private async Task<long> Receipts(string key, CancellationToken token)
    {
        await using var query = database.Data.CreateCommand("SELECT count(*) FROM job_receipt WHERE batch=$1");
        query.Parameters.AddWithValue(key);
        return (long)(await query.ExecuteScalarAsync(token))!;
    }

    [Fact]
    [Trait("KnownIssue", "134")]
    public Task SynchronousSqlBodyCannotDelayPerAttemptTimeoutUntilPhysicalReturn() =>
        AssertSynchronousDeadline("sync");

    [Fact]
    public Task SynchronousSqlBodyAfterYieldPublishesTimeoutBeforeRollback() =>
        AssertSynchronousDeadline("sync-after-yield");

    private async Task AssertSynchronousDeadline(string mode)
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal(database.Data);
        await using var provider = Provider(journal);
        var start = await Start(provider, Definition(timed: true, retry: false, pool: false), new("sync-body", mode), ct);
        await journal.Entered.Task.WaitAsync(ct);
        var output = start.WaitForOutputAsync(ct).AsTask();
        bool logicalTimeoutBeforeReturn;
        try
        {
            await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, ct));
            logicalTimeoutBeforeReturn = output.IsCompleted && !journal.PhysicallyReturned.Task.IsCompleted;
            Assert.Equal(0L, await Receipts("sync-body", ct));
        }
        finally { journal.SyncRelease.Set(); }
        var failure = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => output);
        Assert.Equal("WF-STEP-TIMEOUT", failure.Failure?.Code);
        await start.WaitForSettlementAsync(ct);
        Assert.True(logicalTimeoutBeforeReturn,
            "WithStepTimeout did not publish its failure while the synchronous transaction remained blocked.");
        Assert.Equal(0L, await Receipts("sync-body", ct));
        journal.SyncRelease.Dispose();
    }

    [Fact]
    [Trait("KnownIssue", "135")]
    public Task QueryCancellationFromSeparateDatabaseTimeoutRetriesWithStableOperation() =>
        AssertQueryRetry("query-cancelled", structured: false);

    [Fact]
    public Task TranslatedSqlCancellationRetainsRetryPolicyAndOperation() =>
        AssertQueryRetry("translated-query-cancelled", structured: false);

    [Fact]
    public Task ParallelSqlBranchRetriesIndependentQueryCancellation() =>
        AssertQueryRetry("query-cancelled", structured: true);

    private async Task AssertQueryRetry(string mode, bool structured)
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal(database.Data);
        await using var provider = Provider(journal);
        var definition = structured
            ? Workflow.Ephemeral<Work>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<Work>(work => work).Delay(TimeSpan.FromMilliseconds(80))
                .Parallel<int>(parallel => parallel.Branch<Work>(AuthoredBranchId.Create("posting"), s => s.Value,
                    branch => branch.Then<PostSql>().WithRetry(2).Return(s => s.Value.Applied)))
                .WhenAll((state, outputs) => state.Value with { Applied = outputs.Single().Result })
                .End(s => s.Value.Applied).Build()
            : Definition(timed: false, retry: true, pool: false);
        var run = await Start(provider, definition, new("query-timeout", mode), ct);
        var error = await Record.ExceptionAsync(async () => Assert.Equal(1, await run.WaitForOutputAsync(ct)));
        Assert.Equal((true, false), Assert.Single(journal.QueryCancellations));
        Assert.True(error is null, $"Independent query cancellation should retry. Outcome={error}; attempts={string.Join(",", journal.Calls.Select(call => call.Attempt))}; receipts={await Receipts("query-timeout", ct)}");
        Assert.Equal(new[] { 1, 2 }, journal.Calls.Select(call => call.Attempt));
        Assert.Single(journal.Calls.Select(call => call.Operation).Distinct());
        Assert.Equal(1L, await Receipts("query-timeout", ct));
    }

    [Fact]
    public async Task TimedOutSqlBodyRetainsTransientSlotAndSettlementUntilItRollsBack()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal(database.Data);
        await using var provider = Provider(journal);
        var first = await Start(provider, Definition(timed: true, retry: false, pool: true), new("old-sql", "gate"), ct);
        await journal.Entered.Task.WaitAsync(ct);
        try
        {
            var failed = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(() => first.WaitForOutputAsync(ct).AsTask());
            Assert.Equal("WF-STEP-TIMEOUT", failed.Failure?.Code);
            var settlement = first.WaitForSettlementAsync(ct).AsTask();
            Assert.False(settlement.IsCompleted);
            var next = await Start(provider, Definition(timed: false, retry: false, pool: true), new("next-sql", ""), ct);
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, ct);
            Assert.DoesNotContain(journal.Calls, call => call.Key == "next-sql");
            Assert.Equal(0L, await Receipts("old-sql", ct));
            Assert.False(settlement.IsCompleted);
            journal.Release.TrySetResult();
            await settlement;
            Assert.Equal(1, await next.WaitForOutputAsync(ct));
            Assert.Equal(1L, await Receipts("next-sql", ct));
            Assert.Equal(0L, await Receipts("old-sql", ct));
        }
        finally { journal.Release.TrySetResult(); }
    }

    [Fact]
    public async Task TimedOutRetryDoesNotEnterWhilePriorProtectedTransactionStillOwnsPoolSlot()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal(database.Data);
        await using var provider = Provider(journal);
        var run = await Start(provider, Definition(timed: true, retry: true, pool: true), new("retry-sql", "gate-retry"), ct);
        await journal.Entered.Task.WaitAsync(ct);
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1400), TimeProvider.System, ct);
            Assert.Single(journal.Calls);
            Assert.Equal(0L, await Receipts("retry-sql", ct));
            journal.Release.TrySetResult();
            Assert.Equal(1, await run.WaitForOutputAsync(ct));
            Assert.Equal(new[] { 1, 2 }, journal.Calls.Select(call => call.Attempt));
            Assert.Single(journal.Calls.Select(call => call.Operation).Distinct());
            Assert.Equal(1L, await Receipts("retry-sql", ct));
        }
        finally { journal.Release.TrySetResult(); }
    }

    [Fact]
    public async Task HostStopReportsIncompleteWhileAnOwnedPostgresTransactionHasNotPhysicallySettled()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new Journal(database.Data);
        await using var provider = Provider(journal);
        var run = await Start(provider, Definition(timed: false, retry: false, pool: true), new("shutdown-sql", "gate"), ct);
        await journal.Entered.Task.WaitAsync(ct);
        var lifetime = provider.GetRequiredService<IEphemeralWorkflowHostLifetime>();
        try
        {
            var stop = Assert.IsType<EphemeralHostShutdownResult.Incomplete>(
                await lifetime.StopAsync(TimeSpan.FromMilliseconds(200), ct));
            Assert.Equal(EphemeralHostShutdownIncompleteReason.DeadlineElapsed, stop.Reason);
            Assert.True(stop.PendingWorkCount > 0);
            Assert.False(journal.PhysicallyReturned.Task.IsCompleted);
            Assert.False(run.WaitForSettlementAsync(ct).IsCompleted);
            journal.Release.TrySetResult();
            await run.WaitForSettlementAsync(ct);
            Assert.IsType<EphemeralHostShutdownResult.Completed>(await lifetime.StopAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(0L, await Receipts("shutdown-sql", ct));
        }
        finally { journal.Release.TrySetResult(); }
    }
}
