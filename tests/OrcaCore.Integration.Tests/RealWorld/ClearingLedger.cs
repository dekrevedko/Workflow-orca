using Npgsql;
using Interruption = OrcaCore.Integration.Tests.RealWorld.ClearingCrashExamples.Interruption;

namespace OrcaCore.Integration.Tests.RealWorld;

// One receipt protects a whole slice of merchant payments, including the clearing transfer.
internal sealed class ClearingLedger(NpgsqlDataSource data, int stopAt, bool afterCommit, Interruption scenario)
{
    internal const int Slices = 16;
    internal const int Merchants = 1000;
    internal record Slice(int Bank, int Number, int Total = 0);

    internal async Task InitializeAsync(CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            CREATE TABLE clearing_account (bank int PRIMARY KEY, balance int NOT NULL);
            INSERT INTO clearing_account VALUES (1,0),(2,0);
            CREATE TABLE clearing_receipt (bank int, slice int, operation text UNIQUE NOT NULL,
                PRIMARY KEY (bank,slice));
            CREATE TABLE clearing_payment (bank int, slice int, merchant int, amount int NOT NULL,
                PRIMARY KEY (bank,slice,merchant),
                FOREIGN KEY (bank,slice) REFERENCES clearing_receipt);
            CREATE TABLE clearing_call (bank int, slice int, operation text NOT NULL, attempt int, wave_stop int);
            CREATE TABLE clearing_marker (kind text, slice int, bank int, PRIMARY KEY (kind,slice,bank));
            """);
        await command.ExecuteNonQueryAsync(token);
    }

    // Use a separate connection so the parent can observe a stop before the business commit.
    private async Task MarkAsync(string kind, Slice slice, CancellationToken token)
    {
        await using var command = data.CreateCommand("""
            INSERT INTO clearing_marker VALUES ($1,$2,$3) ON CONFLICT DO NOTHING
            """);
        command.Parameters.AddWithValue(kind);
        command.Parameters.AddWithValue(slice.Number);
        command.Parameters.AddWithValue(slice.Bank);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task WaitForBothAsync(string kind, int number, CancellationToken token)
    {
        await using var query = data.CreateCommand("""
            SELECT count(*) FROM clearing_marker WHERE kind=$1 AND slice=$2
            """);
        query.Parameters.AddWithValue(kind);
        query.Parameters.AddWithValue(number);
        while ((long)(await query.ExecuteScalarAsync(token))! != 2)
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
    }

    internal static bool StopsDuringBackoff(Interruption mode) =>
        mode is Interruption.RetryDelay or Interruption.WorkflowDeadline;

    private bool StopsDuringRetry => scenario is Interruption.ExpiredRetry or Interruption.ExhaustedRetry;

    internal async Task WaitForCrashPointAsync(TimeProvider clock, CancellationToken token)
    {
        await WaitForBothAsync("paused", stopAt, token);
        if (!StopsDuringBackoff(scenario)) return;

        // An exception alone does not prove the driver committed a retry. Require a live
        // retry timer for attempt two at both banks before allowing either process to exit.
        await using var query = data.CreateCommand("""
            SELECT min(fire_at),count(DISTINCT bank) FROM (
                SELECT 1 AS bank, t.fire_at FROM bank1.orcacore_timers t
                JOIN bank1.orcacore_events e ON e.payload->>'timerId'=t.timer_id::text
                WHERE e.event_type='WorkflowTimerScheduledEvent' AND e.payload->>'wakeupName' LIKE '%:retry:2'
                UNION ALL
                SELECT 2, t.fire_at FROM bank2.orcacore_timers t
                JOIN bank2.orcacore_events e ON e.payload->>'timerId'=t.timer_id::text
                WHERE e.event_type='WorkflowTimerScheduledEvent' AND e.payload->>'wakeupName' LIKE '%:retry:2'
            ) pending
            """);
        while (true)
        {
            await using (var reader = await query.ExecuteReaderAsync(token))
            {
                await reader.ReadAsync(token);
                if (reader.GetInt64(1) == 2)
                {
                    Assert.True(reader.GetFieldValue<DateTimeOffset>(0) > clock.GetUtcNow(),
                        "The worker missed the retry delay.");
                    return;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
        }
    }

    private async Task PauseAsync(Slice slice, int attempt, CancellationToken token)
    {
        // Backoff does not consume the next attempt's timeout (#96, #117).
        // Fail attempt one, then crash only after both banks enter attempt two.
        if (StopsDuringRetry && attempt == 1)
            throw new IOException(afterCommit ? "Lost clearing acknowledgement." : "Posting rolled back.");
        if (StopsDuringRetry) Assert.Equal(2, attempt);
        await MarkAsync("paused", slice, token);
        if (StopsDuringBackoff(scenario))
        {
            await WaitForBothAsync("paused", slice.Number, token);
            throw new IOException(afterCommit ? "Lost clearing acknowledgement." : "Posting rolled back.");
        }
        await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
    }

    internal sealed class Post(ClearingLedger ledger) : IStep<Slice>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Slice> context, CancellationToken token)
        {
            var slice = context.State;
            if (slice.Total != 0 || context.ForEachItem?.Index != slice.Number - 1)
                throw new InvalidOperationException("Recovered the wrong slice or uncommitted state.");

            context.ReplaceState(slice with { Total = -1 });
            try
            {
                await ledger.PostAsync(slice, context.Execution.OperationId.Value,
                    context.Execution.AttemptNumber, token);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DeadlockDetected)
            {
                await ledger.MarkAsync("40P01", slice, token);
                throw;
            }

            context.ReplaceState(slice with { Total = slice.Bank * Merchants });
            return new StepResult.Completed();
        }
    }

    private async Task PostAsync(Slice slice, string operation, int attempt, CancellationToken token)
    {
        await using var connection = await data.OpenConnectionAsync(token);
        await using var call = new NpgsqlCommand("INSERT INTO clearing_call VALUES ($1,$2,$3,$4,$5)", connection);
        call.Parameters.AddWithValue(slice.Bank);
        call.Parameters.AddWithValue(slice.Number);
        call.Parameters.AddWithValue(operation);
        call.Parameters.AddWithValue(attempt);
        call.Parameters.AddWithValue(stopAt);
        await call.ExecuteNonQueryAsync(token);

        await using var tx = await connection.BeginTransactionAsync(token);
        async Task<int> Write(string sql, params object[] values)
        {
            await using var command = new NpgsqlCommand(sql, connection, tx);
            foreach (var value in values) command.Parameters.AddWithValue(value);
            return await command.ExecuteNonQueryAsync(token);
        }

        var inserted = await Write("""
            INSERT INTO clearing_receipt VALUES ($1,$2,$3) ON CONFLICT (bank,slice) DO NOTHING
            """, slice.Bank, slice.Number, operation);
        if (inserted == 1)
        {
            await Write("""
                INSERT INTO clearing_payment SELECT $1,$2,n,$1 FROM generate_series(1,$3) n
                """, slice.Bank, slice.Number, Merchants);

            // At each phase's second slice the two banks lock accounts in opposite order.
            // Other slices have independent writes so both transactions can pause together.
            if (slice.Number is 2 or 7 or 12)
            {
                await Write("SET LOCAL deadlock_timeout = '100ms'");
                const string transfer = "UPDATE clearing_account SET balance=balance+$1 WHERE bank=$2";
                var amount = slice.Bank * Merchants;
                await Write(transfer, -amount, slice.Bank);
                await MarkAsync("locked", slice, token);
                await WaitForBothAsync("locked", slice.Number, token);
                await Write(transfer, amount, 3 - slice.Bank);
            }

            if (slice.Number == stopAt && !afterCommit)
                await PauseAsync(slice, attempt, token);
        }
        await tx.CommitAsync(token);
        if (slice.Number == stopAt && afterCommit)
            await PauseAsync(slice, attempt, token);
    }

    internal async Task CheckAsync(int committed, int rounds, int workersPerBank, CancellationToken token)
    {
        // Reconcile each bank and slice individually. A net total would mask offsetting errors.
        await using var check = data.CreateCommand("""
            WITH expected AS (
                SELECT bank, slice FROM generate_series(1,2) bank CROSS JOIN generate_series(1,$1) slice
                WHERE slice <> $3
            ), actual AS (
                SELECT bank,slice,count(*) AS payments,
                    count(*) FILTER (WHERE merchant BETWEEN 1 AND $2 AND amount=bank) AS correct
                FROM clearing_receipt LEFT JOIN clearing_payment USING (bank,slice)
                GROUP BY bank,slice
            )
            SELECT (SELECT count(*) FROM expected e FULL JOIN actual a USING (bank,slice)
                    WHERE e.bank IS NULL OR a.bank IS NULL OR payments<>$2 OR correct<>$2),
                   (SELECT count(*) FROM clearing_call c JOIN clearing_receipt r USING (bank,slice)
                    WHERE c.operation<>r.operation),
                   (SELECT count(DISTINCT slice) FROM clearing_marker WHERE kind='40P01'),
                   (SELECT balance FROM clearing_account WHERE bank=1),
                   (SELECT balance FROM clearing_account WHERE bank=2),
                   (SELECT count(DISTINCT m.slice) FROM clearing_marker m
                    JOIN clearing_call c USING (bank,slice)
                    WHERE m.kind='40P01' AND c.attempt=2)
            """);
        check.Parameters.AddWithValue(committed);
        check.Parameters.AddWithValue(Merchants);
        // With no attempts left, the rollback at slice 10 stands. Slice 5 committed before the crash.
        check.Parameters.AddWithValue(scenario == Interruption.ExhaustedRetry ? 10 : 0);
        await using var rows = await check.ExecuteReaderAsync(token);
        Assert.True(await rows.ReadAsync(token));
        Assert.Equal(0L, rows.GetInt64(0));
        Assert.Equal(0L, rows.GetInt64(1));
        Assert.Equal(rounds, rows.GetInt64(2));
        Assert.Equal(rounds * Merchants, rows.GetInt32(3));
        Assert.Equal(-rounds * Merchants, rows.GetInt32(4));
        // With competing hosts a physical replay can win before the failure commits (#130).
        if (workersPerBank == 1) Assert.Equal(rounds, rows.GetInt64(5));
        await CheckDeadlinesAsync(rounds, token);
    }

    private async Task CheckDeadlinesAsync(int rounds, CancellationToken token)
    {
        // A crash during backoff leaves a fresh attempt two. An admitted second
        // attempt can expire offline and only a remaining third attempt can retry.
        var resumed = scenario switch
        {
            Interruption.InFlight => 1,
            Interruption.ExpiredRetry => 3,
            Interruption.ExhaustedRetry => (int?)null,
            _ => 2
        };
        await using var query = data.CreateCommand("""
            SELECT bank,slice,wave_stop,attempt FROM clearing_call WHERE slice IN (5,10)
            GROUP BY bank,slice,wave_stop,attempt
            ORDER BY bank,slice,CASE wave_stop WHEN 5 THEN 1 WHEN 10 THEN 2 ELSE 3 END,attempt
            """);
        await using var rows = await query.ExecuteReaderAsync(token);
        List<(int Bank, int Slice, int Wave, int Attempt)> actual = [], expected = [];
        while (await rows.ReadAsync(token))
            actual.Add((rows.GetInt32(0), rows.GetInt32(1), rows.GetInt32(2), rows.GetInt32(3)));
        foreach (var bank in new[] { 1, 2 })
        {
            expected.Add((bank, 5, 5, 1));
            if (StopsDuringRetry) expected.Add((bank, 5, 5, 2));
            if (rounds >= 2)
            {
                if (resumed.HasValue) expected.Add((bank, 5, 10, resumed.Value));
                expected.Add((bank, 10, 10, 1));
                if (StopsDuringRetry) expected.Add((bank, 10, 10, 2));
            }
            if (rounds == 3 && resumed.HasValue) expected.Add((bank, 10, 0, resumed.Value));
        }
        Assert.Equal(expected, actual);
    }
}
