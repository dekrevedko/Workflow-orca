using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Diagnostics;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerTimerSchedulerCertificationTests : TimerSchedulerCertificationTests, IAsyncLifetime
{
    private readonly SqlServerContainerFixture container;
    private SqlServerWorkflowStore? store;
    private readonly string schema = SqlServerContainerFixture.CreateSchemaName();

    public SqlServerTimerSchedulerCertificationTests(SqlServerContainerFixture container)
    {
        this.container = container;
    }

    public async ValueTask InitializeAsync() =>
        store = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-704")]
    public async Task LocalTimeoutRetainsCapacityUntilReturn(bool beforePublication)
    {
        await InstanceOwnerTests.VerifyLocalReturnAsync((IWorkflowEventStore)CreateTimerScheduler(), beforePublication,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task CoalescedResourceWakeDrainsEveryEligiblePage()
    {
        await InstanceOwnerTests.VerifyCoalescedPagesAsync((IWorkflowEventStore)CreateTimerScheduler(), TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task LocalQueueRetiresCancelledAndTransferredWaits()
    {
        await InstanceOwnerTests.VerifyLocalQueueAsync((IWorkflowEventStore)CreateTimerScheduler(), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-704")]
    public async Task CommittedStartOutlivesSharedTurn(bool local)
    {
        await InstanceOwnerTests.VerifyLateSharedGrantAsync((IWorkflowEventStore)CreateTimerScheduler(), local,
            TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(61000)]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-3)]
    [InlineData(-4)]
    [Trait("AC", "AC-704")]
    public async Task LocalDispatchConfirmation(int replyMs)
    {
        await InstanceOwnerTests.VerifyLocalReplyAsync((IWorkflowEventStore)CreateTimerScheduler(), replyMs,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task BlockedBudgetAllowsIndependentCatalogAppendCancellationAndRecovery()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);
        await using var database = new SqlConnection(container.ConnectionString);
        var barrier = new InstanceOwnerTests.BudgetBarrier();
        using var observer = new BudgetWriteObserver(schema, barrier);
        await InstanceOwnerTests.VerifyOrdinaryIsolationAsync((IWorkflowEventStore)CreateTimerScheduler(),
            peer, barrier, TestContext.Current.CancellationToken, database, $"[{schema}].");
    }

    private sealed class BudgetWriteObserver : IObserver<DiagnosticListener>,
        IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly IDisposable all;
        private readonly string table;
        private readonly InstanceOwnerTests.BudgetBarrier? barrier;
        private readonly string records;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<SqlTransaction, List<(string Family, int Bytes)>> writes = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<IDisposable> subscriptions = new();

        internal BudgetWriteObserver(string schema, InstanceOwnerTests.BudgetBarrier? barrier = null)
        {
            table = $"[{schema}].orcacore_ordinary_budgets";
            records = $"[{schema}].orcacore_workflow_records";
            this.barrier = barrier;
            all = DiagnosticListener.AllListeners.Subscribe(this);
        }

        void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "SqlClientDiagnosticListener")
                subscriptions.Enqueue(listener.Subscribe(this, name => name == SqlClientCommandBefore.Name));
        }

        void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is not SqlClientCommandBefore before || before.Command.Transaction is not { } transaction) return;
            var command = before.Command;
            var sql = command.CommandText;
            if (sql.StartsWith($"insert into {table}(", StringComparison.Ordinal) ||
                sql.StartsWith($"update {table} ", StringComparison.Ordinal))
            {
                if (barrier is null) writes.TryAdd(transaction, []);
                else barrier.ReachAsync().GetAwaiter().GetResult();
            }
            if (!writes.TryGetValue(transaction, out var batch) ||
                !sql.Contains(records, StringComparison.Ordinal) ||
                !command.Parameters.Contains("@family") || !command.Parameters.Contains("@payload")) return;
            var characters = sql.Length + command.Parameters.Cast<SqlParameter>()
                .Sum(p => p.Value is string text ? text.Length : 0);
            batch.Add(((string)command.Parameters["@family"].Value, characters * sizeof(char)));
        }

        internal void AssertCompactAdmission()
        {
            // Measure only the fixed example's command and string arguments,
            // independent of network latency or a particular execution plan.
            Assert.Contains(writes.Values, batch =>
                batch.Select(row => row.Family).Order().SequenceEqual(["checkpoint", "outbox", "projection", "summary"]) &&
                batch.All(row => row.Bytes < 8000));
        }

        public void OnError(Exception error) { }
        public void OnCompleted() { }

        public void Dispose()
        {
            all.Dispose();
            while (subscriptions.TryDequeue(out var subscription)) subscription.Dispose();
        }
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task AtomicOrdinaryDispatch()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);
        await using var database = new SqlConnection(container.ConnectionString);
        using var observer = new BudgetWriteObserver(schema);
        await InstanceOwnerTests.VerifyOrdinaryAsync((IWorkflowEventStore)CreateTimerScheduler(),
            peer, TestContext.Current.CancellationToken, database, $"[{schema}].");
        observer.AssertCompactAdmission();
    }

    [Fact]
    [Trait("AC", "AC-704")]
    public async Task DisposingOwnerDuringBlockedRenewalReleasesCleanly()
    {
        await using var database = new SqlConnection(container.ConnectionString);
        await InstanceOwnerTests.VerifyCancelledRenewalAsync((IWorkflowEventStore)CreateTimerScheduler(),
            database, $"[{schema}].", TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-648")]
    public async Task BlockedOwnerRenewalTimesOutAndCannotReviveAfterTakeover()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);
        await InstanceOwnerTests.VerifyBlockedRenewalAsync((IWorkflowEventStore)CreateTimerScheduler(),
            peer, TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("AC", "AC-648")]
    public async Task DeadlockVictimReloadsTheCommittedEpochBeforeRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        await InstanceOwnerTests.VerifyDeadlockRecoveryAsync((IWorkflowEventStore)CreateTimerScheduler(),
            async (id, update) =>
            {
                async Task ProbeAsync(Action collide)
                {
                    await using var probe = new SqlConnection(container.ConnectionString);
                    await probe.OpenAsync(ct);
                    await using var tx = (SqlTransaction)await probe.BeginTransactionAsync(ct);
                    await ReadLockedAsync(probe, tx, id, "updlock", ct);
                    collide();
                    await ReadLockedAsync(probe, tx, id, "xlock", ct);
                }

                // Prime the detector with a read-only deadlock. Even then the provider's
                // five-second timeout can win. Recreate only that missed collision, on the
                // same epoch, and require SQL Server to abort the actual provider update.
                const int maxAttempts = 3;
                for (var attempt = 1; ; attempt++)
                {
                    Assert.Equal(1205, await ForceConflictAsync(id, ProbeAsync, ct));
                    var error = await ForceConflictAsync(id, update, ct);
                    if (error != -2 || attempt == maxAttempts)
                    {
                        Assert.Equal(1205, error);
                        return;
                    }
                    TestContext.Current.TestOutputHelper?.WriteLine(
                        $"Provider timed out before deadlock detection on attempt {attempt}. Recreating the conflict.");
                }
            }, ct);
    }

    private async Task<int> ForceConflictAsync(Guid id, Func<Action, Task> update, CancellationToken ct)
    {
        // The peer holds S while the writer holds U. Both seek conversion.
        await using var peer = new SqlConnection(container.ConnectionString);
        await peer.OpenAsync(ct);
        await using var tx = (SqlTransaction)await peer.BeginTransactionAsync(ct);
        await using var priority = new SqlCommand("set deadlock_priority high", peer, tx);
        await priority.ExecuteNonQueryAsync(ct);
        var before = await ReadLockedAsync(peer, tx, id, "holdlock", ct);
        Task<string>? competing = null;
        Exception? failure;
        try
        {
            failure = await Record.ExceptionAsync(() =>
                update(() => competing = ReadLockedAsync(peer, tx, id, "updlock", ct)));
        }
        finally
        {
            if (competing is not null) Assert.Equal(before, await competing);
        }
        Assert.NotNull(competing);
        var error = Assert.IsType<SqlException>(failure).Number;
        await tx.CommitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return error;
    }

    private async Task<string> ReadLockedAsync(SqlConnection connection, SqlTransaction tx, Guid id, string hint, CancellationToken ct)
    {
        var table = SqlServerSchema.QuoteSchema(schema) + ".orcacore_instance_authority";
        await using var read = new SqlCommand($"select payload from {table} with ({hint}, rowlock) " +
            "where instance_id=@id", connection, tx);
        read.Parameters.AddWithValue("@id", id);
        return Assert.IsType<string>(await read.ExecuteScalarAsync(ct));
    }

    [Fact]
    [Trait("AC", "AC-648")]
    public async Task CompetingStoresRejectExpiredExecutionAuthority()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);
        await InstanceOwnerTests.VerifyStoreAsync((IWorkflowEventStore)CreateTimerScheduler(),
            TestContext.Current.CancellationToken, peer,
            new SqlServerResourceGovernanceStore(await container.CreateDocumentsAsync(schema)));
    }

    [Fact]
    [Trait("AC", "AC-651")]
    public async Task ReplacementRejectsStaleTimerAndContinuationDisposition()
    {
        var peer = new SqlServerWorkflowStore(await container.CreateDocumentsAsync(schema), TimeProvider.System);
        await VerifyCompetingStoresAsync(CreateTimerScheduler(), peer, TestContext.Current.CancellationToken);
    }

    protected override ITimerScheduler CreateTimerScheduler() =>
        store ?? throw new InvalidOperationException("SQL Server timer scheduler is not initialized.");
}
