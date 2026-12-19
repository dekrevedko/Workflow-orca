using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

[Trait("Container", "PostgreSql")]
public sealed class DeadlockRecoveryTests
{
    [Fact]
    public async Task Issue130_DeadlockVictimAndCommittedRetryAreDistinctObservations()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = budget.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        await using var data = NpgsqlDataSource.Create(db.GetConnectionString());
        await using var setup = data.CreateCommand("""
            create table accounts (id int primary key, balance int not null);
            insert into accounts values (1, 0), (2, 0);
            create table receipts (operation text primary key, account int not null, cents int not null);
            """);
        await setup.ExecuteNonQueryAsync(ct);
        var posting = new PostTransfer(data);
        var definition = Workflow.Durable<Transfer>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Transfer>(transfer => transfer)
            .Then<PostTransfer>().WithRetry(3, TimeSpan.FromMilliseconds(100))
            .End(s => s.Value).Build();

        IHost Worker()
        {
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.Services.AddSingleton(posting);
            builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(db.GetConnectionString(), "public"));
            builder.Services.AddOrcaCoreDurableEngine(DurableTestHosts.CreateOptions()).AddWorkflow(definition);
            return builder.Build();
        }

        using var first = Worker();
        using var second = Worker();
        await first.StartAsync(ct);
        await second.StartAsync(ct);
        var transfers = new[] { new Transfer(1, 100), new Transfer(2, 60) };
        async Task<WorkflowInstanceHandle<Transfer>> Start(IHost worker, Transfer transfer) =>
            (await worker.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference)
                .StartOrGetAsync(transfer, StartIdempotencyKey.Create($"transfer-{transfer.Account}"), ct)).GetHandleOrThrow();
        var instances = await Task.WhenAll(Start(first, transfers[0]), Start(second, transfers[1]));
        Assert.Equal(transfers, await Task.WhenAll(instances.Select(handle => handle.WaitForOutputAsync(ct).AsTask())));
        await first.StopAsync(ct);
        await second.StopAsync(ct);

        Assert.NotEmpty(posting.Victims);
        var store = first.Services.GetRequiredService<IWorkflowEventStore>();
        var operations = new List<string>();
        for (var i = 0; i < instances.Length; i++)
        {
            var calls = posting.Calls.Where(call => call.Transfer == transfers[i]).ToArray();
            operations.Add(Assert.Single(calls.Select(call => call.Operation).Distinct()));
            // This workflow schedules only retry timers. A deadlock in a losing physical call
            // does not imply the winning transition committed an ordinal advance.
            var history = await store.LoadTailAsync(new WorkflowStreamId(instances[i].InstanceId), StreamVersion.Empty, ct);
            var retries = history.OfType<WorkflowTimerScheduledEvent>().ToArray();
            Assert.Equal(Enumerable.Range(1, retries.Length + 1), calls.Select(call => call.Attempt).Distinct().Order());
            foreach (var retry in retries)
                Assert.Single(history.OfType<WorkflowTimerFiredEvent>(), fired => fired.TimerId.Equals(retry.TimerId));
        }
        Assert.NotEqual(operations[0], operations[1]);
        Assert.All(posting.Victims, operation => Assert.Contains(operation, operations));

        await using var state = data.CreateCommand("""
            select account, cents, operation from receipts order by account;
            select balance from accounts order by id;
            """);
        await using var reader = await state.ExecuteReaderAsync(ct);
        for (var i = 0; i < transfers.Length; i++)
        {
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(transfers[i], new Transfer(reader.GetInt32(0), reader.GetInt32(1)));
            Assert.Equal(operations[i], reader.GetString(2));
        }
        Assert.False(await reader.ReadAsync(ct));
        Assert.True(await reader.NextResultAsync(ct));
        var balances = new List<int>();
        while (await reader.ReadAsync(ct)) balances.Add(reader.GetInt32(0));
        Assert.Equal(new[] { 40, -40 }, balances);
        Assert.Equal(0, balances.Sum());
    }

    public sealed record Transfer(int Account, int Cents);

    private sealed class PostTransfer(NpgsqlDataSource data) : IStep<Transfer>
    {
        private readonly TaskCompletionSource bothLocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int locked;
        public ConcurrentQueue<(Transfer Transfer, string Operation, int Attempt)> Calls { get; } = new();
        public ConcurrentQueue<string> Victims { get; } = new();

        public async ValueTask<StepResult> ExecuteAsync(StepContext<Transfer> context, CancellationToken token)
        {
            var transfer = context.State;
            var operation = context.Execution.OperationId.Value;
            var attempt = context.Execution.AttemptNumber;
            Calls.Enqueue((transfer, operation, attempt));
            await using var connection = await data.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await using var receipt = new NpgsqlCommand(
                "insert into receipts values ($1, $2, $3) on conflict do nothing", connection, transaction);
            receipt.Parameters.AddWithValue(operation);
            receipt.Parameters.AddWithValue(transfer.Account);
            receipt.Parameters.AddWithValue(transfer.Cents);
            if (await receipt.ExecuteNonQueryAsync(token) == 1)
            {
                await Update(transfer.Account, transfer.Cents);
                if (attempt == 1)
                {
                    if (Interlocked.Increment(ref locked) == 2) bothLocked.TrySetResult();
                    await bothLocked.Task.WaitAsync(token);
                }
                try { await Update(transfer.Account == 1 ? 2 : 1, -transfer.Cents); }
                catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.DeadlockDetected)
                {
                    Victims.Enqueue(operation);
                    throw;
                }
            }
            await transaction.CommitAsync(token);
            return new StepResult.Completed();

            async Task Update(int account, int cents)
            {
                await using var update = new NpgsqlCommand("update accounts set balance = balance + $1 where id = $2",
                    connection, transaction);
                update.Parameters.AddWithValue(cents);
                update.Parameters.AddWithValue(account);
                Assert.Equal(1, await update.ExecuteNonQueryAsync(token));
            }
        }
    }
}
