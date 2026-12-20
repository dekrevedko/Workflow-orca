using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Durable.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class TransactionRecoveryExamples(JobDatabase database) : IClassFixture<JobDatabase>
{
    public sealed record Posting(string Batch, int Account, int Cents, string Fault = "", int Phase = 0);
    public sealed record PostingBatch(Posting[] Postings, int Settled = 0);

    public sealed class Ledger(NpgsqlDataSource data)
    {
        public ConcurrentQueue<(Posting Posting, string Operation, int Attempt, DateTimeOffset At)> Calls { get; } = new();
        public TaskCompletionSource FirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource bothLocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int locked;
        private int deadlocks;

        public int Deadlocks => Volatile.Read(ref deadlocks);

        internal async Task Initialize(string batch, int accounts, CancellationToken token)
        {
            await using var setup = data.CreateCommand("""
                CREATE TABLE IF NOT EXISTS recovery_accounts (
                    batch text NOT NULL, account integer NOT NULL, balance integer NOT NULL,
                    PRIMARY KEY(batch, account));
                CREATE TABLE IF NOT EXISTS recovery_receipts (
                    batch text NOT NULL, operation text NOT NULL, account integer NOT NULL, cents integer NOT NULL,
                    PRIMARY KEY(batch, operation));
                """);
            await setup.ExecuteNonQueryAsync(token);
            await using var command = data.CreateCommand("""
                INSERT INTO recovery_accounts SELECT $1, n, 0 FROM generate_series(1,$2) AS n;
                """);
            command.Parameters.AddWithValue(batch);
            command.Parameters.AddWithValue(accounts);
            await command.ExecuteNonQueryAsync(token);
        }

        public async Task PostAsync(StepContext<Posting> context, CancellationToken token)
        {
            var posting = context.State;
            var operation = context.Execution.OperationId.Value;
            var attempt = context.Execution.AttemptNumber;
            Calls.Enqueue((posting, operation, attempt, DateTimeOffset.UtcNow));
            await using var connection = await data.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);

            await using var receipt = new NpgsqlCommand("""
                INSERT INTO recovery_receipts VALUES ($1,$2,$3,$4) ON CONFLICT DO NOTHING
                """, connection, transaction);
            receipt.Parameters.AddWithValue(posting.Batch);
            receipt.Parameters.AddWithValue(operation);
            receipt.Parameters.AddWithValue(posting.Account);
            receipt.Parameters.AddWithValue(posting.Cents);
            if (await receipt.ExecuteNonQueryAsync(token) == 0)
            {
                await transaction.CommitAsync(token);
                return;
            }

            await Update(posting.Account, posting.Cents);
            if (posting.Fault == "deadlock")
            {
                if (attempt == 1)
                {
                    if (Interlocked.Increment(ref locked) == 2) bothLocked.TrySetResult();
                    await bothLocked.Task.WaitAsync(token);
                }

                await Update(posting.Account == 1 ? 2 : 1, -posting.Cents);
            }

            if (posting.Fault is "hold" or "long-hold")
            {
                FirstWrite.TrySetResult();
                await Task.Delay(posting.Fault == "long-hold" ? TimeSpan.FromSeconds(3) : TimeSpan.FromMilliseconds(450), TimeProvider.System, token);
            }

            if (attempt == 1 && posting.Fault is "rollback" or "retry-delay" or "always-fail")
            {
                // A failed PostgreSQL statement aborts the transaction, including the receipt.
                await using var invalid = new NpgsqlCommand("SELECT 1 / 0", connection, transaction);
                FirstWrite.TrySetResult();
                await invalid.ExecuteNonQueryAsync(token);
            }

            if (posting.Fault == "always-fail")
                throw new IOException("This posting is rejected on every attempt.");

            if (posting.Fault == "attempt-state" && attempt == 1)
            {
                context.ReplaceState(posting with { Cents = -9999 });
                throw new IOException("Lost connection before commit.");
            }

            await transaction.CommitAsync(token);
            if (attempt == 1 && posting.Fault == "lost-ack")
            {
                FirstWrite.TrySetResult();
                throw new IOException("Transaction committed but acknowledgement was lost.");
            }

            async Task Update(int account, int cents)
            {
                await using var update = new NpgsqlCommand("""
                    UPDATE recovery_accounts SET balance=balance+$3 WHERE batch=$1 AND account=$2
                    """, connection, transaction);
                update.Parameters.AddWithValue(posting.Batch);
                update.Parameters.AddWithValue(account);
                update.Parameters.AddWithValue(cents);
                try
                {
                    Assert.Equal(1, await update.ExecuteNonQueryAsync(token));
                }
                catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DeadlockDetected)
                {
                    Interlocked.Increment(ref deadlocks);
                    throw;
                }
            }
        }

        internal async Task<(long Receipts, long Balance)> Totals(string batch, CancellationToken token)
        {
            await using var command = data.CreateCommand("""
                SELECT (SELECT count(*) FROM recovery_receipts WHERE batch=$1),
                       (SELECT sum(balance) FROM recovery_accounts WHERE batch=$1)
                """);
            command.Parameters.AddWithValue(batch);
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            return (reader.GetInt64(0), reader.GetInt64(1));
        }

        internal async Task<int[]> Balances(string batch, CancellationToken token)
        {
            await using var command = data.CreateCommand(
                "SELECT balance FROM recovery_accounts WHERE batch=$1 ORDER BY account");
            command.Parameters.AddWithValue(batch);
            await using var reader = await command.ExecuteReaderAsync(token);
            var balances = new List<int>();
            while (await reader.ReadAsync(token))
                balances.Add(reader.GetInt32(0));
            return balances.ToArray();
        }
    }

    public sealed class PostTransaction(Ledger ledger) : IStep<Posting>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Posting> context, CancellationToken token)
        {
            await ledger.PostAsync(context, token);
            context.ReplaceState(context.State with { Phase = context.State.Phase + 1 });
            return new StepResult.Completed();
        }
    }

    private static Action<IServiceCollection> Configure(Ledger ledger) => services =>
    {
        services.AddSingleton(ledger);
        services.AddTransient<PostTransaction>();
    };

    private static CancellationTokenSource Budget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        return budget;
    }

    private static string Batch() => Guid.NewGuid().ToString("N");

    private static DurableWorkflowDefinition<Posting, Posting> PostingDefinition(int maxAttempts = 3, TimeSpan? delay = null) =>
        Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .Then<PostTransaction>().WithRetry(maxAttempts, delay)
            .End(s => s.Value).Build();

    [Fact]
    public async Task AbortedTaxPostingRollsBackReceiptAndBalanceBeforeSuccessfulRetry()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 1, ct);
        await using var cluster = new RecoveryWorkers<Posting, Posting>(database, PostingDefinition(), Configure(ledger));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var posting = new Posting(batch, 1, 1250, "rollback");
        var id = await cluster.StartAsync(first, posting, batch, ct);
        var remote = await cluster.ReopenAsync(second, id.InstanceId, ct);
        Assert.Equal(posting with { Phase = 1 }, await remote.WaitForOutputAsync(ct));
        Assert.Equal((1L, 1250L), await ledger.Totals(batch, ct));
        Assert.Equal(new[] { 1, 2 }, ledger.Calls.Select(call => call.Attempt).Distinct().Order());
        Assert.Single(ledger.Calls.Select(call => call.Operation).Distinct());
    }

    [Fact]
    public async Task FailedPostingDoesNotCommitAttemptLocalStateToNextRetry()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 1, ct);
        await using var cluster = new RecoveryWorkers<Posting, Posting>(database, PostingDefinition(), Configure(ledger));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var posting = new Posting(batch, 1, 575, "attempt-state");
        var id = await cluster.StartAsync(first, posting, batch, ct);
        var remote = await cluster.ReopenAsync(second, id.InstanceId, ct);
        Assert.Equal(posting with { Phase = 1 }, await remote.WaitForOutputAsync(ct));
        Assert.All(ledger.Calls, call => Assert.Equal(575, call.Posting.Cents));
        Assert.Equal((1L, 575L), await ledger.Totals(batch, ct));
    }

    [Fact]
    public async Task ExhaustedChargeLeavesNoCommittedReceiptOrAccountChange()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 1, ct);
        await using var cluster = new RecoveryWorkers<Posting, Posting>(database, PostingDefinition(2), Configure(ledger));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var id = await cluster.StartAsync(first, new Posting(batch, 1, 840, "always-fail"), batch, ct);
        var remote = await cluster.ReopenAsync(second, id.InstanceId, ct);
        WorkflowInstanceSnapshot snapshot;
        do
        {
            snapshot = await remote.GetSnapshotAsync(ct);
            if (snapshot.CompletedAt is null) await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
        } while (snapshot.CompletedAt is null);
        Assert.Equal(WorkflowInstanceStatus.Failed, snapshot.Status);
        Assert.Equal((0L, 0L), await ledger.Totals(batch, ct));
        Assert.Equal(new[] { 1, 2 }, ledger.Calls.Select(call => call.Attempt).Distinct().Order());
    }

    [Fact]
    public async Task LostBankAcknowledgementDoesNotDuplicatePostingOnReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 1, ct);
        await using var cluster = new RecoveryWorkers<Posting, Posting>(database,
            PostingDefinition(delay: TimeSpan.FromSeconds(2)), Configure(ledger));
        var first = await cluster.AddAsync(ct);
        var posting = new Posting(batch, 1, 7250, "lost-ack");
        var id = await cluster.StartAsync(first, posting, batch, ct);
        await ledger.FirstWrite.Task.WaitAsync(ct);
        await cluster.RemoveAsync(first);
        Assert.Equal((1L, 7250L), await ledger.Totals(batch, ct));
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var reopened = await cluster.ReopenAsync(peer, id.InstanceId, ct);
        Assert.Equal(posting with { Phase = 1 }, await reopened.WaitForOutputAsync(ct));
        Assert.Equal((1L, 7250L), await ledger.Totals(batch, ct));
        Assert.Single(ledger.Calls.Select(call => call.Operation).Distinct());
        Assert.Equal(new[] { 1, 2 }, ledger.Calls.Select(call => call.Attempt).Distinct().Order());
    }

    [Fact]
    public async Task RetryBackoffSurvivesShutdownAfterAbortedImport()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 1, ct);
        var delay = TimeSpan.FromSeconds(3);
        await using var cluster = new RecoveryWorkers<Posting, Posting>(database, PostingDefinition(delay: delay), Configure(ledger));
        var first = await cluster.AddAsync(ct);
        var posting = new Posting(batch, 1, 250, "retry-delay");
        var id = await cluster.StartAsync(first, posting, batch, ct);
        await ledger.FirstWrite.Task.WaitAsync(ct);
        await cluster.RemoveAsync(first);
        Assert.Equal((0L, 0L), await ledger.Totals(batch, ct));
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var resumed = await cluster.ReopenAsync(peer, id.InstanceId, ct);
        Assert.Equal(posting with { Phase = 1 }, await resumed.WaitForOutputAsync(ct));
        var calls = ledger.Calls.GroupBy(call => call.Attempt).OrderBy(group => group.Key)
            .Select(group => group.OrderBy(call => call.At).First()).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.True(calls[1].At - calls[0].At >= delay, "Persisted backoff ran early.");
        Assert.Single(calls.Select(call => call.Operation).Distinct());
        Assert.Equal((1L, 250L), await ledger.Totals(batch, ct));
    }

    [Fact]
    public async Task TwoWorkersRecoverRealPostgreSqlDeadlockAndConserveFunds()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 2, ct);
        await using var cluster = new RecoveryWorkers<Posting, Posting>(database, PostingDefinition(), Configure(ledger));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var starts = await Task.WhenAll(
            cluster.StartAsync(first, new Posting(batch, 1, 100, "deadlock"), batch + "-a", ct),
            cluster.StartAsync(second, new Posting(batch, 2, 60, "deadlock"), batch + "-b", ct));
        await Task.WhenAll(starts.Select(start => start.WaitForOutputAsync(ct).AsTask()));
        Assert.Equal((2L, 0L), await ledger.Totals(batch, ct));
        Assert.Equal(new[] { 40, -40 }, await ledger.Balances(batch, ct));
        Assert.NotEqual(0, ledger.Deadlocks);
        // The attempt number is not checked: DR-035 lets both workers run the same attempt.
        Assert.Equal(2, ledger.Calls.Select(call => call.Operation).Distinct().Count());
    }

    [Fact]
    public async Task RepeatedAuthoredPostingVisitsUseDistinctOperationIds()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 1, ct);
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .Then<PostTransaction>()
            .Then<PostTransaction>()
            .End(s => s.Value).Build();
        await using var cluster = new RecoveryWorkers<Posting, Posting>(database, definition, Configure(ledger));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var id = await cluster.StartAsync(first, new Posting(batch, 1, 300), batch, ct);
        var remote = await cluster.ReopenAsync(second, id.InstanceId, ct);
        Assert.Equal(2, (await remote.WaitForOutputAsync(ct)).Phase);
        Assert.Equal(2, ledger.Calls.Select(call => call.Operation).Distinct().Count());
        Assert.Equal((2L, 600L), await ledger.Totals(batch, ct));
    }

    [Fact]
    public async Task IdenticalLineItemsKeepSeparateReceiptsAndBoundedForEachJoins()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 1, ct);
        var definition = Workflow.Durable<PostingBatch>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting[]>(postings => new PostingBatch(postings))
            .ForEach<Posting, Posting, int>(s => s.Value.Postings, ForEachOptions.Create(24, 4),
                item => item.Item, body => body.Then<PostTransaction>().WithRetry(3).Return(s => s.Value.Cents))
            .WhenAll((state, results) => state.Value with { Settled = results.Sum(r => r.Result) })
            .End(s => s.Value.Settled).Build();
        await using var cluster = new RecoveryWorkers<Posting[], int>(database, definition, Configure(ledger));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var lines = Enumerable.Repeat(new Posting(batch, 1, 200, "hold"), 16).ToArray();
        var id = await cluster.StartAsync(first, lines, batch, ct);
        var remote = await cluster.ReopenAsync(second, id.InstanceId, ct);
        Assert.Equal(3200, await remote.WaitForOutputAsync(ct));
        Assert.Equal((16L, 3200L), await ledger.Totals(batch, ct));
        Assert.Equal(16, ledger.Calls.Select(call => call.Operation).Distinct().Count());
    }

    [Theory(Skip = KnownContractGaps.Issue + "88", SkipUnless = nameof(KnownContractGaps.Enabled), SkipType = typeof(KnownContractGaps))]
    [InlineData(24)]
    [InlineData(96)]
    public async Task ThreeWorkersConserveBalancesAcrossConcurrentSettlementBatches(int size)
    {
        using var budget = Budget();
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = budget.Token;
        var ledger = new Ledger(database.Data);
        var batch = Batch();
        await ledger.Initialize(batch, 12, ct);
        await using var cluster = new RecoveryWorkers<Posting, Posting>(database, PostingDefinition(), Configure(ledger));
        var workers = new IHost[] { await cluster.AddAsync(ct), await cluster.AddAsync(ct), await cluster.AddAsync(ct) };
        var postings = Enumerable.Range(1, size).Select(i => new Posting(batch, i % 12 + 1, i * 10,
            i % 4 == 0 ? "rollback" : i % 11 == 0 ? "long-hold" : "hold")).ToArray();
        var completed = new List<Posting>();
        foreach (var wave in postings.Select((posting, index) => (posting, index)).Chunk(24))
        {
            completed.AddRange(await Task.WhenAll(wave.Select(async entry =>
            {
                var instance = await cluster.StartAsync(workers[entry.index % workers.Length],
                    entry.posting, batch + entry.index, ct);
                return await instance.WaitForOutputAsync(ct);
            })));
        }

        Assert.All(completed, posting => Assert.Equal(1, posting.Phase));
        Assert.Equal(((long)size, (long)postings.Sum(p => p.Cents)), await ledger.Totals(batch, ct));
        Assert.Equal(Enumerable.Range(1, 12).Select(account => postings.Where(p => p.Account == account).Sum(p => p.Cents)),
            await ledger.Balances(batch, ct));
        Assert.Equal(size, ledger.Calls.Select(call => call.Operation).Distinct().Count());
    }
}
