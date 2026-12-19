using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OrcaCore.Hosting;
using Testcontainers.PostgreSql;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class EphemeralAttemptBoundaryTests
{
    private static readonly TimeSpan Due = TimeSpan.FromSeconds(1);
    private static readonly StartIdempotencyKey Key = StartIdempotencyKey.Create("post");

    [Theory]
    [InlineData("delay", false)]
    [InlineData("wait", false)]
    [InlineData("deadline", false)]
    [InlineData("delay", true)]
    public async Task Issue132_ClockCorrectionCannotStrandTheOnlyTimer(string kind, bool betweenReads)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new CorrectedClock();
        using var provider = Provider(new ServiceCollection().AddSingleton<TimeProvider>(clock));
        var start = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x);
        var approval = WorkflowEventContract.Create(EventName.Create("approval"), EventContractVersion.Initial);
        var flow = kind switch
        {
            "delay" => start.Delay(Due).End(s => s.Value).Build(),
            "wait" => start.Wait(approval, _ => CorrelationId.Create("order"), Due).End(s => s.Value).Build(),
            _ => start.CompleteWithin(Due).Wait(approval, _ => CorrelationId.Create("order")).End(s => s.Value).Build()
        };
        var instance = (await provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow)
            .GetHandleOrThrow().StartOrGetAsync(125, Key, ct)).GetHandleOrThrow();
        Assert.Equal(Due, clock.Armed);
        clock.Fire(TimeSpan.FromMilliseconds(900), betweenReads);
        Assert.Equal(WorkflowInstanceStatus.Waiting, (await instance.GetSnapshotAsync(ct)).Status);
        Assert.Equal(TimeSpan.FromMilliseconds(100), clock.Armed);
        clock.Fire(Due, false);
        await instance.WaitForSettlementAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        var final = await instance.GetSnapshotAsync(ct);
        Assert.Equal(kind switch
        {
            "delay" => WorkflowInstanceStatus.Completed,
            "wait" => WorkflowInstanceStatus.Failed,
            _ => WorkflowInstanceStatus.TimedOut
        }, final.Status);
        if (kind == "delay") Assert.Equal(125, await instance.WaitForOutputAsync(ct));
        if (kind == "wait") Assert.Equal("WF-WAIT-TIMEOUT", final.Failure?.Code);
        Assert.Equal(Timeout.InfiniteTimeSpan, clock.Armed);
    }

    // A single one-shot clock. UTC can step back either before the signal
    // or after the callback reads the deadline and before the pump claims it.
    private sealed class CorrectedClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        private bool reportDue;
        private Action? callback;
        public TimeSpan Armed { get; private set; } = Timeout.InfiniteTimeSpan;
        public override DateTimeOffset GetUtcNow()
        {
            if (!reportDue) return now;
            reportDue = false;
            return DateTimeOffset.UnixEpoch + Due;
        }

        public void Fire(TimeSpan elapsed, bool betweenReads)
        {
            Assert.NotEqual(Timeout.InfiniteTimeSpan, Armed);
            Armed = Timeout.InfiniteTimeSpan;
            now = DateTimeOffset.UnixEpoch + elapsed;
            reportDue = betweenReads;
            callback!();
        }

        public override ITimer CreateTimer(TimerCallback action, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback = () => action(state);
            Armed = dueTime;
            return new Wake(this);
        }

        private sealed class Wake(CorrectedClock owner) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) { owner.Armed = dueTime; return true; }
            public void Dispose() => owner.Armed = Timeout.InfiniteTimeSpan;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Fact]
    [Trait("Container", "PostgreSql")]
    public Task Issue134_TimeoutPublishesWhileSynchronousTransactionOwnsCapacity() => ExerciseAsync(true, false);

    [Fact]
    [Trait("Container", "PostgreSql")]
    public Task Issue135_IndependentQueryCancellationRetriesAfterRollback() => ExerciseAsync(false, false);

    [Fact]
    [Trait("Container", "PostgreSql")]
    public Task Issue135_ConfiguredRetryAlsoCoversInitialDispatch() => ExerciseAsync(false, true);

    private static async Task ExerciseAsync(bool block, bool initial)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        await using var observer = new NpgsqlConnection(db.GetConnectionString());
        await observer.OpenAsync(ct);
        await using (var schema = new NpgsqlCommand("create table receipts(attempt integer primary key)", observer))
            await schema.ExecuteNonQueryAsync(ct);

        using var release = new ManualResetEventSlim();
        var step = new Posting(db.GetConnectionString(), block, release);
        using var provider = Provider(new ServiceCollection().AddSingleton(step));
        var start = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(x => x);
        if (!initial) start.Delay(TimeSpan.FromMilliseconds(50));
        var flow = (block ? start.Then<Posting>().WithStepTimeout(Due) : start.Then<Posting>().WithRetry(2))
            .End(s => s.Value).Build();
        var handle = provider.GetRequiredService<IWorkflowDefinitionRegistry>().Register(flow).GetHandleOrThrow();
        var instance = (await handle.StartOrGetAsync(125, Key, ct)).GetHandleOrThrow();
        if (block)
        {
            try
            {
                await step.Entered.Task.WaitAsync(ct);
                var failure = await Assert.ThrowsAsync<WorkflowOutputUnavailableException>(async () =>
                    await instance.WaitForOutputAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(4), ct));
                Assert.Equal("WF-STEP-TIMEOUT", failure.Failure?.Code);
                Assert.False(instance.WaitForSettlementAsync(ct).IsCompleted);
                Assert.False(step.Returned);
            }
            finally { release.Set(); }
        }
        else
        {
            Assert.Equal(125, await instance.WaitForOutputAsync(ct));
            Assert.True(step.QueryCancelledIndependently);
            Assert.Equal([1, 2], step.Attempts.Select(a => a.AttemptNumber));
            Assert.Single(step.Attempts.Select(a => a.OperationId).Distinct());
        }
        await instance.WaitForSettlementAsync(ct);
        Assert.True(step.Returned);
        await using var receipts = new NpgsqlCommand("select attempt from receipts", observer);
        await using var reader = await receipts.ExecuteReaderAsync(ct);
        if (!block)
        {
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(2, reader.GetInt32(0));
        }
        Assert.False(await reader.ReadAsync(ct));
    }

    private static ServiceProvider Provider(IServiceCollection services)
    {
        services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [StepExecutionThrottle.For<Posting>(1)] },
            TransientPools = []
        });
        return services.BuildServiceProvider();
    }

    private sealed class Posting(string connectionString, bool block, ManualResetEventSlim release) : IStep<int>
    {
        internal ConcurrentQueue<StepExecutionContext> Attempts { get; } = new();
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool QueryCancelledIndependently;
        internal volatile bool Returned;

        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Attempts.Enqueue(context.Execution);
            try
            {
                using var connection = new NpgsqlConnection(connectionString);
                connection.Open();
                using var transaction = connection.BeginTransaction();
                using var insert = new NpgsqlCommand("insert into receipts values ($1)", connection, transaction);
                insert.Parameters.AddWithValue(context.Execution.AttemptNumber);
                insert.ExecuteNonQuery();
                Entered.TrySetResult();
                if (block)
                {
                    if (!release.Wait(TimeSpan.FromSeconds(12))) throw new TimeoutException();
                    transaction.Rollback();
                    return new StepResult.Completed();
                }
                if (context.Execution.AttemptNumber == 1)
                {
                    using var query = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                    using var command = new NpgsqlCommand("select pg_sleep(3)", connection, transaction);
                    try { await command.ExecuteNonQueryAsync(query.Token); }
                    catch (OperationCanceledException)
                    {
                        QueryCancelledIndependently = query.IsCancellationRequested && !token.IsCancellationRequested;
                        throw;
                    }
                }
                transaction.Commit();
                return new StepResult.Completed();
            }
            finally { Returned = true; }
        }
    }
}
