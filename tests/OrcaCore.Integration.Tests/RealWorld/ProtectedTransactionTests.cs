using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore.Durable.Hosting;
using OrcaCore.Examples.PostgreSql;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.ProviderCertification;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;

namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed partial class ProtectedTransactionTests : IAsyncLifetime
{
    private readonly JobDatabase database = new();
    private static readonly ResourcePoolName LedgerPool = ResourcePoolName.Create("settlement-lane");
    private static readonly ResourcePoolName SignerPool = ResourcePoolName.Create("signing-lane");
    private static readonly WorkflowEventContract CommitOrder =
        WorkflowEventContract.Create(EventName.Create("bank-commit-order"), EventContractVersion.Initial);

    public ValueTask InitializeAsync() => database.InitializeAsync();
    public ValueTask DisposeAsync() => database.DisposeAsync();

    public sealed record Posting(string Reference, int Account, int Cents, string Mode = "", int Applied = 0);
    public sealed record Batch(Posting[] Lines, int Applied = 0);
    public sealed record Attempt(string Reference, InstanceId Instance, string Operation, int Number, LeaseProtectionToken Token);

    public sealed class BankLedger(NpgsqlDataSource data)
    {
        internal ProtectedEvidenceStore? Evidence { get; init; }
        internal ConcurrentQueue<Guid> Workers { get; } = new();
        public ConcurrentQueue<Attempt> Attempts { get; } = new();
        private readonly ConcurrentDictionary<LeaseProtectionToken, int> active = new();
        private readonly ConcurrentDictionary<LeaseProtectionToken, byte> settled = new();
        internal ConcurrentQueue<LeaseProtectionToken> Overlaps { get; } = new();
        public void Enter(LeaseProtectionToken token)
        {
            if (active.AddOrUpdate(token, 1, (_, count) => count + 1) > 1) Overlaps.Enqueue(token);
        }
        public void Leave(LeaseProtectionToken token)
        {
            active.AddOrUpdate(token, 0, (_, count) => count - 1);
            settled.TryAdd(token, 0);
        }
        public bool IsSettled(LeaseProtectionToken token) => settled.ContainsKey(token) && active.GetValueOrDefault(token) == 0;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Abort { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RolledBack { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<InstanceId> RejectionEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishRejection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool GateRejection { get; init; }
        public bool GateRollback { get; init; }
        public TaskCompletionSource FinishPosting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ParentEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<(long Version, byte[] Workflow, long Sequence, byte[] Governance)> ParentReads { get; } = new();

        internal async Task CaptureParentAsync(InstanceId instance, CancellationToken token)
        {
            ParentEntered.TrySetResult();
            // Capture both committed positions in one PostgreSQL statement before the parent returns.
            await using var command = data.CreateCommand("""
                select w.stream_version, w.payload, g.sequence, g.payload
                from orcacore_checkpoints w cross join orcacore_resource_governance_records g
                where w.instance_id = $1 and g.partition_id = 'bank'
                order by g.sequence desc limit 1
                """);
            command.Parameters.AddWithValue(instance.Value);
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            ParentReads.Enqueue((reader.GetInt64(0), reader.GetFieldValue<byte[]>(1),
                reader.GetInt64(2), reader.GetFieldValue<byte[]>(3)));
        }
        private int entered;
        private int rollbacks;

        internal async Task Initialize(CancellationToken token)
        {
            if (Evidence is not null) await Evidence.InitializeAsync(token);
            await using var setup = data.CreateCommand("""
                CREATE TABLE protected_accounts (account integer PRIMARY KEY, balance integer NOT NULL);
                CREATE TABLE protected_receipts (
                    operation text PRIMARY KEY, reference text NOT NULL, account integer NOT NULL,
                    cents integer NOT NULL, lease_token text NOT NULL
                );
                INSERT INTO protected_accounts SELECT n,0 FROM generate_series(1,8) n;
                """);
            await setup.ExecuteNonQueryAsync(token);
        }

        internal async Task Apply(StepContext<Posting> context, CancellationToken token)
        {
            var posting = context.State;
            var lease = context.ResourceLease ?? throw new InvalidOperationException("Posting entered without both resource tickets.");
            var operation = context.Execution.OperationId.Value;
            var attempt = context.Execution.AttemptNumber;
            Attempts.Enqueue(new(posting.Reference, context.Execution.WorkflowInstanceId, operation, attempt, lease.ProtectionToken));

            await using var connection = await data.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);

            await using var receipt = new NpgsqlCommand("""
                INSERT INTO protected_receipts VALUES ($1,$2,$3,$4,$5) ON CONFLICT DO NOTHING
                """, connection, transaction);
            receipt.Parameters.AddWithValue(operation);
            receipt.Parameters.AddWithValue(posting.Reference);
            receipt.Parameters.AddWithValue(posting.Account);
            receipt.Parameters.AddWithValue(posting.Cents);
            receipt.Parameters.AddWithValue(lease.ProtectionToken.Value);
            if (await receipt.ExecuteNonQueryAsync(token) == 0)
            {
                await transaction.CommitAsync(token);
                return;
            }

            await using var update = new NpgsqlCommand(
                "UPDATE protected_accounts SET balance=balance+$2 WHERE account=$1", connection, transaction);
            update.Parameters.AddWithValue(posting.Account);
            update.Parameters.AddWithValue(posting.Cents);
            Assert.Equal(1, await update.ExecuteNonQueryAsync(token));

            if (posting.Mode is "abort-after-sql" or "escaped-send" && attempt == 1)
            {
                if (GateRollback)
                {
                    Entered.TrySetResult();
                    await FinishPosting.Task.WaitAsync(token);
                }
                if (posting.Mode == "escaped-send") await Evidence!.SendAsync(operation, token);
                await using var invalid = new NpgsqlCommand("SELECT 1/0", connection, transaction);
                try { await invalid.ExecuteNonQueryAsync(token); }
                catch (PostgresException) when (Evidence is not null)
                {
                    await transaction.RollbackAsync(token);
                    if (posting.Mode != "escaped-send") await Evidence.RecordAsync("RolledBack", token);
                    throw new IOException("Posting outcome unavailable.");
                }
            }
            if (posting.Mode == "timeout-first" && attempt == 1)
            {
                Entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
            }
            if (posting.Mode == "wait-before-commit")
            {
                Entered.TrySetResult();
                await FinishPosting.Task.WaitAsync(token);
            }
            if (posting.Mode == "wait-for-abort")
            {
                if (Interlocked.Increment(ref entered) >= 2) Entered.TrySetResult();
                await Abort.Task;
                await transaction.RollbackAsync(CancellationToken.None);
                if (Interlocked.Increment(ref rollbacks) >= 2) RolledBack.TrySetResult();
                throw new IOException("Synthetic downstream rollback was verified.");
            }
            if (posting.Mode is "hold" or "long-hold")
            {
                await using var hold = new NpgsqlCommand("SELECT pg_sleep($1)", connection, transaction);
                hold.Parameters.AddWithValue(posting.Mode == "hold" ? 0.2 : 2.1);
                await hold.ExecuteNonQueryAsync(token);
            }

            await transaction.CommitAsync(token);
            if (posting.Mode == "ack-lost" && attempt == 1)
            {
                Entered.TrySetResult();
                throw new IOException(Evidence is null ? "Posting committed but the response was lost." : "Posting outcome unavailable.");
            }
        }

        internal async Task<(long Receipts, int[] Balances)> Read(CancellationToken token)
        {
            await using var command = data.CreateCommand("""
                SELECT (SELECT count(*) FROM protected_receipts),
                    ARRAY(SELECT balance FROM protected_accounts ORDER BY account)
                """);
            await using var reader = await command.ExecuteReaderAsync(token);
            Assert.True(await reader.ReadAsync(token));
            return (reader.GetInt64(0), reader.GetFieldValue<int[]>(1));
        }
    }

    public sealed class BookPosting(BankLedger ledger, Guid worker = default) : IStep<Posting>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Posting> context, CancellationToken token)
        {
            var protection = context.ResourceLease?.ProtectionToken ?? throw new InvalidOperationException("Missing protected token.");
            ledger.Workers.Enqueue(worker);
            ledger.Enter(protection);
            try
            {
                await ledger.Apply(context, token);
                context.ReplaceState(context.State with { Applied = 1 });
                return new StepResult.Completed();
            }
            finally { ledger.Leave(protection); }
        }
    }

    public sealed class RejectPosting(BankLedger ledger) : IStep<Posting>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Posting> context, CancellationToken token)
        {
            if (ledger.GateRejection)
            {
                ledger.RejectionEntered.TrySetResult(context.Execution.WorkflowInstanceId);
                await ledger.FinishRejection.Task.WaitAsync(token);
            }
            if (ledger.Evidence is not null) await ledger.Evidence.RecordAsync("Rejected", token);
            return new StepResult.Failed(new Rejected());
        }
    }

    public sealed class SendReceipt(BankLedger ledger) : IStep<Posting>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Posting> context, CancellationToken token)
        {
            Assert.Null(context.ResourceLease);
            await ledger.CaptureParentAsync(context.Execution.WorkflowInstanceId, token);
            return new StepResult.Completed();
        }
    }

    private sealed class Rejected() : OrcaCoreException("BANK-INVALID-POSTING", "Account rejected before any transaction.");

    private static ResourceLeaseRequest Lease() =>
        ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(LedgerPool), ResourceLeaseRequirement.Require(SignerPool));

    private static DurableResourcePoolOptions Pools(int lanes) => new()
    {
        PartitionId = ResourceGovernancePartitionId.Create("bank"),
        Pools =
        [
            DurableResourcePoolDefinition.Create(LedgerPool, lanes, TimeSpan.FromMinutes(10)),
            DurableResourcePoolDefinition.Create(SignerPool, lanes, TimeSpan.FromMinutes(10))
        ]
    };

    private static CancellationTokenSource Budget(int seconds = 70)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        return budget;
    }

    private static Action<IServiceCollection> Configure(BankLedger ledger) =>
        services => services.AddSingleton(ledger).AddOrcaCoreEventReader(CommitOrder)
            .AddTransient<BookPosting>().AddTransient<RejectPosting>().AddTransient<SendReceipt>();

    private static Action<IServiceCollection> ConfigureWithEvidence<T>(BankLedger ledger) =>
        services =>
        {
            Configure(ledger)(services);
            ledger.Evidence!.Register<T>(services);
        };

    private static DurableWorkflowDefinition<Posting, int> Definition(TimeSpan? backoff = null) =>
        Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .AcquireResources(Lease(), scope => scope.Then<BookPosting>().WithRetry(3, backoff))
            .End(s => s.Value.Applied).Build();

    private static IDurableResourceLeaseDiagnostics Diagnostics(IHost host) =>
        host.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>();

    private static IDurableResourceLeaseRecovery Recovery(IHost host) =>
        host.Services.GetRequiredService<IDurableResourceLeaseRecovery>();

    private static async Task AssertReserved(IHost host, int expected, CancellationToken token)
    {
        var pools = await host.Services.GetRequiredService<IDurableResourcePoolManagement>().ListAsync(token);
        Assert.Equal(2, pools.Count);
        Assert.All(pools, pool => Assert.Equal(expected, pool.ReservedUnits));
    }

    private static async Task<WorkflowInstanceSnapshot> Terminal(WorkflowInstanceHandle handle, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var snapshot = await handle.GetSnapshotAsync(budget.Token);
            if (snapshot.CompletedAt is not null) return snapshot;
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, budget.Token);
        }
    }

    [Fact]
    public async Task LostBankCommitAcknowledgementPreservesProtectedOperationAndTokenOnReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data);
        await ledger.Initialize(ct);
        await using var cluster = new RecoveryWorkers<Posting, int>(database, Definition(TimeSpan.FromSeconds(3)), Configure(ledger), Pools(1));
        var first = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, new("lost-bank-response", 1, 4900, "ack-lost"), "lost-bank-response", ct);
        await ledger.Entered.Task.WaitAsync(ct);
        await cluster.RemoveAsync(first);
        Assert.Equal(1L, (await ledger.Read(ct)).Receipts);
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var remote = await cluster.ReopenAsync(peer, instance.InstanceId, ct);
        Assert.Equal(1, await remote.WaitForOutputAsync(ct));
        var calls = ledger.Attempts.ToArray();
        Assert.Equal(new[] { 1, 2 }, calls.Select(call => call.Number).Distinct().Order());
        Assert.Single(calls.Select(call => call.Operation).Distinct());
        Assert.Single(calls.Select(call => call.Token).Distinct());
        var committed = await ledger.Read(ct);
        Assert.Equal(1L, committed.Receipts);
        Assert.Equal(4900, committed.Balances[0]);
    }

    [Fact]
    [Trait("AC", "AC-673")]
    public async Task CooperativeTimedOutProtectedSqlAttemptKeepsExactTicketAndQuarantinesOnScopeExit()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data);
        await ledger.Initialize(ct);
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .AcquireResources(Lease(), scope => scope.Then<BookPosting>()
                .WithStepTimeout(TimeSpan.FromSeconds(2)).WithRetry(2))
            .Then<SendReceipt>()
            .End(s => s.Value.Applied).Build();
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, Configure(ledger), Pools(1));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var start = cluster.StartAsync(first, new("timeout-retry", 1, 3100, "timeout-first"), "timeout-retry", ct);
        await ledger.Entered.Task.WaitAsync(ct);
        var entered = Assert.Single(ledger.Attempts);
        var admission = await ReadCheckpointAsync(entered.Instance, ct);
        var initial = await Diagnostics(second).GetAsync(entered.Token, ct);
        Assert.NotNull(initial);
        Assert.Equal(2, initial.Tickets.Count);
        var instance = await cluster.ReopenAsync(second, entered.Instance, ct);
        var terminal = await Terminal(instance, ct);
        await start;
        var calls = ledger.Attempts.ToArray();
        var committed = await ledger.Read(ct);
        Assert.Equal(new[] { 1, 2 }, calls.Select(call => call.Number));
        Assert.Empty(ledger.Overlaps);
        AssertParentDisposition(ledger, entered, admission);
        Assert.Single(calls.Select(call => call.Operation).Distinct());
        Assert.Single(calls.Select(call => call.Token).Distinct());
        Assert.Equal(1L, committed.Receipts);
        Assert.Equal(3100, committed.Balances[0]);
        var quarantined = await Diagnostics(second).GetAsync(entered.Token, ct);
        Assert.True(quarantined?.Status == DurableResourceLeaseObligationStatus.Quarantined,
            $"After {terminal.Status}, lease status was {quarantined?.Status}; retry calls={string.Join(",", calls.Select(call => call.Number))}.");
        Assert.Equal(initial.Tickets.Select(t => t.TicketId), quarantined!.Tickets.Select(t => t.TicketId));
        await AssertReserved(second, 1, ct);
        // Both SQL invocations settled before this confirmation; the first rolled back and the second committed.
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await Recovery(second).ConfirmProtectedWorkStoppedAsync(entered.Token, StopConfirmationId.Create("sql-settled"), ct));
        await AssertReserved(second, 0, ct);
    }

    [Fact]
    [Trait("KnownIssue", "128")]
    public async Task DefiniteBankRejectionReleasesBothPoolsBeforeNextInvoice()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data) { Evidence = new(database.Data) };
        await ledger.Initialize(ct);
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .AcquireResources(Lease(), scope => scope.If(s => s.Value.Mode == "invalid",
                yes => yes.Then<RejectPosting>(), no => no.Then<BookPosting>()))
            .End(s => s.Value.Applied).Build();
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, ConfigureWithEvidence<RejectPosting>(ledger), Pools(1));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var rejected = await cluster.StartAsync(first, new("bad-account", 1, 200, "invalid"), "bad-account", ct);
        var failure = await Terminal(rejected, ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, failure.Status);
        Assert.Equal("BANK-INVALID-POSTING", failure.Failure?.Code);
        await AssertReserved(second, 0, ct);
        Assert.Empty(ledger.Attempts);
        var next = await cluster.StartAsync(second, new("good-account", 1, 950), "good-account", ct);
        Assert.Equal(1, await next.WaitForOutputAsync(ct));
        await AssertReserved(first, 0, ct);
        Assert.Equal(1L, (await ledger.Read(ct)).Receipts);
    }

    [Fact]
    [Trait("KnownIssue", "77")]
    public async Task LongProtectedTransactionsUnderThreeWorkerLoadReconcileBothPoolsAndEveryAccount()
    {
        using var budget = Budget(150);
        var report = await ProtectedBank.RunAsync(database.ConnectionString, budget.Token);
        Assert.Equal((64, 8, 0, 0), (report.Receipts, report.Rollbacks, report.Reserved, report.Queued));
    }

    [Fact]
    [Trait("KnownIssue", "77")]
    public Task AttestedRollbacksDrainAllFourProtectedPostingWavesWithoutConfirmation() =>
        RunProtectedLoadAsync(reconcile: false);

    [Fact]
    [Trait("KnownIssue", "77")]
    public Task VerifiedStopRecoveryDrainsAllFourProtectedPostingWaves() =>
        RunProtectedLoadAsync(reconcile: true);

    private async Task RunProtectedLoadAsync(bool reconcile)
    {
        using var budget = Budget(150);
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data) { Evidence = reconcile ? null : new(database.Data) };
        await ledger.Initialize(ct);
        var configure = reconcile ? Configure(ledger) : ConfigureWithEvidence<BookPosting>(ledger);
        await using var cluster = new RecoveryWorkers<Posting, int>(database, Definition(), configure, Pools(4));
        var hosts = new[] { await cluster.AddAsync(ct), await cluster.AddAsync(ct), await cluster.AddAsync(ct) };
        const int size = 64;
        var postings = Enumerable.Range(0, size).Select(i => new Posting($"protected-{i}", i % 8 + 1,
            i * 5 + 25, i % 9 == 0 ? "abort-after-sql" : i % 5 == 0 ? "long-hold" : "hold")).ToArray();
        var confirmed = new HashSet<LeaseProtectionToken>();
        foreach (var wave in postings.Select((posting, index) => (posting, index)).Chunk(16))
        {
            var handles = await Task.WhenAll(wave.Select(item =>
                cluster.StartAsync(hosts[item.index % 3], item.posting, item.posting.Reference, ct)));
            if (reconcile) await DrainWithVerifiedStopsAsync(hosts, handles, ledger, confirmed, ct);
            var results = await RequireOutputs(hosts[2], handles, ledger, ct);
            Assert.All(results, value => Assert.Equal(1, value));
        }
        var stored = await ledger.Read(ct);
        Assert.Equal(size, stored.Receipts);
        Assert.Equal(Enumerable.Range(1, 8).Select(account => postings.Where(p => p.Account == account).Sum(p => p.Cents)), stored.Balances);
        Assert.Equal(size, ledger.Attempts.Select(call => call.Operation).Distinct().Count());
        Assert.Equal(size, ledger.Attempts.Select(call => call.Token).Distinct().Count());
        if (!reconcile) Assert.Equal((8, 0), await ledger.Evidence!.CountsAsync(ct));
        await AssertReserved(hosts[2], 0, ct);
        Assert.All(ledger.Attempts, call => Assert.True(ledger.IsSettled(call.Token)));
        var pools = await hosts[2].Services.GetRequiredService<IDurableResourcePoolManagement>().ListAsync(ct);
        Assert.All(pools, pool => Assert.Equal(0, pool.QueuedRequestCount));
        var aborted = postings.Where(p => p.Mode == "abort-after-sql").Select(p => p.Reference).ToHashSet();
        var retried = ledger.Attempts.Where(call => aborted.Contains(call.Reference))
            .DistinctBy(call => call.Token).ToArray();
        Assert.Equal(8, retried.Length);
        if (reconcile) Assert.True(confirmed.SetEquals(retried.Select(call => call.Token)));
        foreach (var call in retried)
        {
            var (_, checkpoint) = await ReadCheckpointAsync(call.Instance, ct);
            var lease = Assert.Single(checkpoint.OwnedObligations, o => o.ProtectionToken == call.Token.Value);
            Assert.Equal("Released", lease.LeasePhase);
            Assert.Equal(reconcile, lease.AcceptedConfirmationId is not null);
        }
    }

    [Fact]
    [Trait("KnownIssue", "77")]
    public async Task ProtectedFanoutJoinsTwelveSqlPostingsAndReleasesEveryItemReservation()
    {
        using var budget = Budget(120);
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data) { Evidence = new(database.Data) };
        await ledger.Initialize(ct);
        var definition = Workflow.Durable<Batch>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting[]>(lines => new Batch(lines))
            .ForEach<Posting, Posting, int>(s => s.Value.Lines, ForEachOptions.Create(24, 4),
                item => item.Item, body => body.AcquireResources(Lease(),
                    scope => scope.Then<BookPosting>().WithRetry(3)).Return(s => s.Value.Applied))
            .WhenAll((batch, results) => batch.Value with { Applied = results.Sum(r => r.Result) })
            .End(s => s.Value.Applied).Build();
        await using var cluster = new RecoveryWorkers<Posting[], int>(database, definition, ConfigureWithEvidence<BookPosting>(ledger), Pools(2));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var third = await cluster.AddAsync(ct);
        var lines = Enumerable.Range(0, 12).Select(i => new Posting($"fanout-{i}", i % 8 + 1, 200,
            i == 0 ? "abort-after-sql" : "hold")).ToArray();
        var instance = await cluster.StartAsync(first, lines, "protected-fanout", ct);
        var remote = await cluster.ReopenAsync(third, instance.InstanceId, ct);
        var references = lines.Select(line => line.Reference).ToArray();
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var output = remote.WaitForOutputAsync(observation.Token).AsTask();
        try
        {
            var final = await FanoutProgress.WaitAsync(
                token => ReadFanoutAsync(instance.InstanceId, references, token), TimeProvider.System, ct);
            Assert.Equal(12, await output);
            Assert.Equal(new FanoutProgress(12, 12, Merged: true, Terminal: true), final);
        }
        catch (TimeoutException error)
        {
            Assert.Fail($"{error.Message} {await Describe(third, [remote], ledger, ct)}");
        }
        finally
        {
            await observation.CancelAsync();
        }

        var stored = await ledger.Read(ct);
        Assert.Equal(12L, stored.Receipts);
        Assert.Equal(2400, stored.Balances.Sum());
        Assert.Equal(12, ledger.Attempts.Select(call => call.Token).Distinct().Count());
        await AssertReserved(second, 0, ct);
    }

    private async Task<FanoutProgress> ReadFanoutAsync(InstanceId instance, string[] references, CancellationToken token)
    {
        // One committed snapshot. Retries, ownership changes and checkpoint rewrites are not progress.
        await using var command = database.Data.CreateCommand("""
            SELECT (SELECT count(DISTINCT reference)::int FROM protected_receipts WHERE reference = ANY($2)),
                   count(*) FILTER (WHERE event_type = 'WorkflowStepCompletedEvent'
                                    AND payload->>'stepPath' LIKE '%:branch-return')::int,
                   count(*) FILTER (WHERE event_type = 'WorkflowStepCompletedEvent'
                                    AND payload->>'stepPath' LIKE '%:merge') > 0,
                   count(*) FILTER (WHERE event_type = 'WorkflowTerminalEvent') > 0
            FROM orcacore_events WHERE stream_id = $1
            """);
        command.Parameters.AddWithValue(instance.Value);
        command.Parameters.AddWithValue(references);
        await using var reader = await command.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        return new(reader.GetInt32(0), reader.GetInt32(1), reader.GetBoolean(2), reader.GetBoolean(3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("KnownIssue", "77")]
    public async Task OfflineBankCommitOrderResumesHeldTwoPoolTicketOnReplacement(bool competingOwner)
    {
        using var budget = Budget();
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data);
        await ledger.Initialize(ct);
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .AcquireResources(Lease(), scope => scope
                .Wait(CommitOrder, s => CorrelationId.Create(s.Value.Reference))
                .Then<BookPosting>())
            .End(s => s.Value.Applied).Build();
        var handoff = competingOwner ? new StorageReservationProbe.StartHandoff() : null;
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, services =>
        {
            Configure(ledger)(services);
            handoff?.Register(services);
        }, Pools(1));
        var first = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, new("offline-transfer", 2, 1800, "long-hold"), "offline-transfer", ct);
        if (handoff is not null)
        {
            var started = await instance.GetSnapshotAsync(ct);
            Assert.Equal(WorkflowInstanceStatus.Running, started.Status);
            Assert.Empty(started.ActiveWaits);
            Assert.Empty(await OutstandingAsync());
            await AssertReserved(first, 0, ct);
            await handoff.ReleaseAsync(instance.InstanceId, first.Services, ct);
        }

        // Waiting for capacity can precede registration of the bank event.
        var parked = await DurableObservation.ReadUntilAsync(instance,
            snapshot => snapshot.ActiveWaits.Count != 0, ct);
        Assert.Equal(WorkflowInstanceStatus.Waiting, parked.Status);
        var wait = Assert.Single(parked.ActiveWaits);
        Assert.Equal(CommitOrder, wait.EventContract);
        Assert.Equal(CorrelationId.Create("offline-transfer"), wait.CorrelationId);

        var held = Assert.Single(await OutstandingAsync());
        Assert.Equal(instance.InstanceId, held.InstanceId);
        Assert.Equal(DurableResourceLeaseObligationStatus.Held, held.Status);
        Assert.Equal(2, held.Tickets.Count);
        await AssertReserved(first, 1, ct);
        await cluster.RemoveAsync(first);
        var ingress = await cluster.AddAsync(ct, configureIngress: services => services.AddOrcaCoreEventReader(CommitOrder));
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(
            WorkflowInboundEvent.Create(CommitOrder, EventId.Create("offline-transfer"), CorrelationId.Create("offline-transfer"),
                null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(instance.InstanceId)), ct));
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var remote = await cluster.ReopenAsync(peer, instance.InstanceId, ct);
        Assert.Equal(1, await remote.WaitForOutputAsync(ct));
        Assert.All(ledger.Attempts, attempt => Assert.Equal(held.ProtectionToken, attempt.Token));
        var stored = await ledger.Read(ct);
        Assert.Equal(1L, stored.Receipts);
        Assert.Equal(1800, stored.Balances[1]);
        var remaining = await Diagnostics(peer).GetAsync(held.ProtectionToken, ct);
        Assert.True(remaining is null or { Status: DurableResourceLeaseObligationStatus.Released },
            $"Completed offline posting retained lease status {remaining?.Status}.");
        await AssertReserved(replacement, 0, ct);

        async Task<List<DurableResourceLeaseObligationSnapshot>> OutstandingAsync()
        {
            var obligations = new List<DurableResourceLeaseObligationSnapshot>();
            await foreach (var obligation in Diagnostics(first).EnumerateOutstandingAsync(ct))
                obligations.Add(obligation);
            return obligations;
        }
    }

    private async Task<string> Describe(IHost host, IEnumerable<WorkflowInstanceHandle<int>> handles, BankLedger ledger,
        CancellationToken token)
    {
        var snapshots = new List<string>();
        foreach (var handle in handles)
        {
            var snapshot = await handle.GetSnapshotAsync(token);
            snapshots.Add($"{snapshot.InstanceId}:{snapshot.Status}:{snapshot.Failure?.Code}:{snapshot.Failure?.Message}");
            if (snapshot.CompletedAt is not null) continue;
            await using var read = database.Data.CreateCommand("""
                select c.stream_version, c.last_step_path, a.recover_at, a.payload::jsonb ->> 'Settlements',
                       a.payload::jsonb #>> '{Current,Epoch}', a.payload::jsonb ->> 'DrivePending', clock_timestamp()
                  from orcacore_checkpoints c join orcacore_instance_authority a using(instance_id)
                 where c.instance_id = $1
                """);
            read.Parameters.AddWithValue(snapshot.InstanceId.Value);
            await using var result = await read.ExecuteReaderAsync(token);
            if (await result.ReadAsync(token))
                snapshots.Add($"v{result[0]} at {result[1]} recover {result[2]} duties {result[3]} " +
                    $"owner {result[4]} pending {result[5]} now {result[6]}");
        }
        var pools = await host.Services.GetRequiredService<IDurableResourcePoolManagement>().ListAsync(token);
        var leases = new List<string>();
        await foreach (var lease in Diagnostics(host).EnumerateOutstandingAsync(token))
            leases.Add($"{lease.InstanceId}:{lease.Status}:{lease.Tickets.Count}");
        var receipts = (await ledger.Read(token)).Receipts;
        var attempts = string.Join(",", ledger.Attempts.GroupBy(a => a.Reference).Select(g => $"{g.Key}({string.Join("/", g.Select(a => a.Number))})"));
        return $"Snapshots=[{string.Join("; ", snapshots)}]; Pools=[{string.Join("; ", pools)}]; Leases=[{string.Join("; ", leases)}]; Receipts={receipts}; Attempts=[{attempts}]";
    }

    private async Task<int[]> RequireOutputs(IHost host, WorkflowInstanceHandle<int>[] handles, BankLedger ledger,
        CancellationToken token)
    {
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(token);
        observation.CancelAfter(TimeSpan.FromSeconds(22));
        try
        {
            return await Task.WhenAll(handles.Select(handle => handle.WaitForOutputAsync(observation.Token).AsTask()));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Assert.Fail(await Describe(host, handles, ledger, token));
            throw;
        }
    }

    [Fact]
    [Trait("KnownIssue", "128")]
    public async Task DefinitePreEffectFailureCannotBecomeTerminalWhileLeaseReleaseCommitIsBlocked()
    {
        using var budget = Budget(45);
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data) { GateRejection = true, Evidence = new(database.Data) };
        await ledger.Initialize(ct);
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .AcquireResources(Lease(), scope => scope.Then<RejectPosting>())
            .End(s => s.Value.Applied).Build();
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, ConfigureWithEvidence<RejectPosting>(ledger), Pools(1));
        var first = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var start = cluster.StartAsync(first, new("pre-effect", 1, 500), "pre-effect", ct);
        var id = await ledger.RejectionEntered.Task.WaitAsync(ct);
        var observer = await cluster.ReopenAsync(peer, id, ct);
        await AssertReserved(peer, 1, ct);
        WorkflowInstanceSnapshot? premature = null;
        await using var connection = await database.Data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            // The lock permits governance reads but prevents the release record from committing.
            await using var hold = new NpgsqlCommand(
                "LOCK TABLE orcacore_resource_governance_records IN SHARE MODE", connection, transaction);
            await hold.ExecuteNonQueryAsync(ct);
            ledger.FinishRejection.TrySetResult();
            var until = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < until)
            {
                var current = await observer.GetSnapshotAsync(ct);
                if (current.CompletedAt is not null)
                {
                    premature = current;
                    await AssertReserved(peer, 1, ct);
                    break;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, ct);
            }
        }
        finally { await transaction.RollbackAsync(CancellationToken.None); }
        await start;
        Assert.Equal(WorkflowInstanceStatus.Failed, (await Terminal(observer, ct)).Status);
        Assert.True(premature is null,
            $"Workflow became {premature?.Status} while both pools still reserved the pre-effect lease and its release append was blocked.");
        await AssertReserved(peer, 0, ct);
    }

    [Fact]
    public async Task TwoQuarantinedSqlTransactionsOnlyReleaseThroughExactCrossWorkerConfirmation()
    {
        using var budget = Budget(65);
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data);
        await ledger.Initialize(ct);
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .AcquireResources(Lease(), scope => scope.Then<BookPosting>())
            .End(s => s.Value.Applied).Build();
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, Configure(ledger), Pools(2));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var starts = new[]
        {
            cluster.StartAsync(first, new("settlement-left", 1, 1000, "wait-for-abort"), "settlement-left", ct),
            cluster.StartAsync(second, new("settlement-right", 2, 2000, "wait-for-abort"), "settlement-right", ct)
        };
        Attempt[] attempts;
        try
        {
            await ledger.Entered.Task.WaitAsync(ct);
            attempts = ledger.Attempts.GroupBy(a => a.Reference).Select(group => group.First()).ToArray();
            Assert.Equal(2, attempts.Length);
            await AssertReserved(peer, 2, ct);
            // Both receipt and account updates are uncommitted while the PostgreSQL transactions are held.
            Assert.Equal(0L, (await ledger.Read(ct)).Receipts);
            var handles = await Task.WhenAll(attempts.Select(a => cluster.ReopenAsync(peer, a.Instance, ct)));
            foreach (var handle in handles)
                Assert.Equal(WorkflowTerminationStatus.Terminated, await handle.TerminateAsync(ct));
            foreach (var attempt in attempts)
            {
                var snapshot = await Diagnostics(peer).GetAsync(attempt.Token, ct);
                Assert.NotNull(snapshot);
                Assert.Equal(DurableResourceLeaseObligationStatus.Quarantined, snapshot.Status);
                Assert.Equal(2, snapshot.Tickets.Count);
            }
            await AssertReserved(peer, 2, ct);
        }
        finally { ledger.Abort.TrySetResult(); }
        await ledger.RolledBack.Task.WaitAsync(ct);
        await Task.WhenAll(starts);
        while (attempts.Any(attempt => !ledger.IsSettled(attempt.Token)))
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
        var rolledBack = await ledger.Read(ct);
        Assert.Equal(0L, rolledBack.Receipts);
        Assert.All(rolledBack.Balances, balance => Assert.Equal(0, balance));

        var sameConfirmation = StopConfirmationId.Create("shared-bank-reconciliation");
        var responses = await Task.WhenAll(
            Recovery(first).ConfirmProtectedWorkStoppedAsync(attempts[0].Token, sameConfirmation, ct).AsTask(),
            Recovery(second).ConfirmProtectedWorkStoppedAsync(attempts[1].Token, sameConfirmation, ct).AsTask());
        Assert.Single(responses, response => response == ProtectedWorkStopConfirmationStatus.Released);
        Assert.Single(responses, response => response == ProtectedWorkStopConfirmationStatus.ConfirmationConflict);
        await AssertReserved(peer, 1, ct);
        var winner = Array.IndexOf(responses, ProtectedWorkStopConfirmationStatus.Released);
        var loser = 1 - winner;
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
            await Recovery(peer).ConfirmProtectedWorkStoppedAsync(attempts[winner].Token, sameConfirmation, ct));
        var secondConfirmation = StopConfirmationId.Create("second-bank-reconciliation");
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released,
            await Recovery(peer).ConfirmProtectedWorkStoppedAsync(attempts[loser].Token, secondConfirmation, ct));
        await AssertReserved(peer, 0, ct);
        Assert.Equal(ProtectedWorkStopConfirmationStatus.ConfirmationConflict,
            await Recovery(peer).ConfirmProtectedWorkStoppedAsync(attempts[loser].Token, sameConfirmation, ct));
    }

    [Fact]
    [Trait("AC", "AC-673")]
    public async Task SuccessfulProtectedPostingCannotEnterParentBeforeGovernanceReleaseCommits()
    {
        using var budget = Budget(50);
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data);
        await ledger.Initialize(ct);
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .AcquireResources(Lease(), scope => scope.Then<BookPosting>())
            .Then<SendReceipt>()
            .End(s => s.Value.Applied).Build();
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, Configure(ledger), Pools(1));
        var first = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var start = cluster.StartAsync(first, new("send-receipt", 1, 500, "wait-before-commit"), "send-receipt", ct);
        await ledger.Entered.Task.WaitAsync(ct);
        var posting = Assert.Single(ledger.Attempts);
        var admission = await ReadCheckpointAsync(posting.Instance, ct);
        var remote = await cluster.ReopenAsync(peer, posting.Instance, ct);
        await AssertReserved(peer, 1, ct);

        await using var connection = await database.Data.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        Guid intent;
        long closingVersion;
        try
        {
            await using var hold = new NpgsqlCommand(
                "LOCK TABLE orcacore_resource_governance_records IN SHARE MODE", connection, transaction);
            await hold.ExecuteNonQueryAsync(ct);
            ledger.FinishPosting.TrySetResult();
            await using var blocked = new NpgsqlCommand("""
                select exists (select 1 from pg_locks where relation = 'orcacore_resource_governance_records'::regclass
                    and mode = 'RowExclusiveLock' and not granted)
                """, connection, transaction);
            while (await blocked.ExecuteScalarAsync(ct) is not true)
            {
                Assert.False(ledger.ParentEntered.Task.IsCompleted);
                await Task.Delay(TimeSpan.FromMilliseconds(15), TimeProvider.System, ct);
            }
            var closing = await ReadCheckpointAsync(posting.Instance, ct);
            closingVersion = closing.Version;
            var lease = Assert.Single(closing.Envelope.OwnedObligations, o => o.ProtectionToken == posting.Token.Value);
            intent = Assert.IsType<OrcaCore.Abstractions.Durable.DurableLeaseSettlement>(lease.Settlement).IntentId;
            Assert.NotEqual(Guid.Empty, intent);
            Assert.Single(ledger.Attempts);
            Assert.False(ledger.ParentEntered.Task.IsCompleted);
        }
        finally
        {
            ledger.FinishPosting.TrySetResult();
            await transaction.RollbackAsync(CancellationToken.None);
        }

        await start;
        Assert.Equal(1, await remote.WaitForOutputAsync(ct));
        Assert.Single(ledger.Attempts);
        Assert.True(closingVersion > admission.Version);
        AssertParentDisposition(ledger, posting, admission, intent, closingVersion);
        Assert.Equal(1L, (await ledger.Read(ct)).Receipts);
        await AssertReserved(peer, 0, ct);
    }

    [Fact]
    public async Task CancelledStartCallerAfterSqlAdmissionCanReopenAndFinishAcceptedProtectedPosting()
    {
        using var budget = Budget(60);
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data);
        await ledger.Initialize(ct);
        var definition = Definition();
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, Configure(ledger), Pools(1));
        var first = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var posting = new Posting("disconnected-client", 1, 890, "wait-before-commit");
        var start = cluster.StartAsync(first, posting, posting.Reference, request.Token);
        await ledger.Entered.Task.WaitAsync(ct);
        var dispatched = Assert.Single(ledger.Attempts);
        request.Cancel();
        ledger.FinishPosting.TrySetResult();
        try { await start; }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        var reopened = await cluster.ReopenAsync(peer, dispatched.Instance, ct);
        var replay = await cluster.StartAsync(peer, posting, posting.Reference, ct);
        Assert.Equal(reopened.InstanceId, replay.InstanceId);
        Assert.Equal(1, Assert.Single(await RequireOutputs(peer, [reopened], ledger, ct)));
        var receipts = await ledger.Read(ct);
        Assert.Equal(1L, receipts.Receipts);
        Assert.Equal(890, receipts.Balances[0]);
        Assert.Single(ledger.Attempts.Select(attempt => attempt.Operation).Distinct());
        Assert.Single(ledger.Attempts.Select(attempt => attempt.Token).Distinct());
    }

    [Fact]
    public async Task ReconciledQuarantineDrainsWaitingProtectedSettlementBacklogAcrossThreeWorkers()
    {
        using var budget = Budget(100);
        var ct = budget.Token;
        var ledger = new BankLedger(database.Data);
        await ledger.Initialize(ct);
        var definition = Workflow.Durable<Posting>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Posting>(posting => posting)
            .Wait(CommitOrder, s => CorrelationId.Create(s.Value.Reference))
            .AcquireResources(Lease(), scope => scope.If(s => s.Value.Mode == "timeout-first",
                timed => timed.Then<BookPosting>().WithStepTimeout(TimeSpan.FromSeconds(3)).WithRetry(2),
                ordinary => ordinary.Then<BookPosting>().WithRetry(3)))
            .End(s => s.Value.Applied).Build();
        await using var cluster = new RecoveryWorkers<Posting, int>(database, definition, Configure(ledger), Pools(4));
        var hosts = new[] { await cluster.AddAsync(ct), await cluster.AddAsync(ct), await cluster.AddAsync(ct) };
        const int size = 24;
        var jobs = Enumerable.Range(0, size).Select(i => new Posting($"reconcile-{i}", i % 8 + 1, 250 + i,
            i < 4 ? "timeout-first" : "hold")).ToArray();
        var handles = new WorkflowInstanceHandle<int>[size];
        for (var i = 0; i < size; i++)
            handles[i] = await cluster.StartAsync(hosts[i % 3], jobs[i], jobs[i].Reference, ct);

        // The ingress receives payment authorizations rapidly while the pool has only four slots.
        var ingress = hosts[2].Services.GetRequiredService<IWorkflowEventIngress>();
        await Task.WhenAll(handles.Select(async (handle, i) =>
        {
            var result = await ingress.AcceptAsync(WorkflowInboundEvent.Create(CommitOrder, EventId.Create(jobs[i].Reference),
                CorrelationId.Create(jobs[i].Reference), null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(handle.InstanceId)), ct);
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(result);
        }));

        var confirmed = new HashSet<LeaseProtectionToken>();
        await DrainWithVerifiedStopsAsync(hosts, handles, ledger, confirmed, ct);
        Assert.NotEmpty(confirmed);
        var results = await RequireOutputs(hosts[2], handles, ledger, ct);
        Assert.All(results, result => Assert.Equal(1, result));
        var stored = await ledger.Read(ct);
        Assert.Equal(size, stored.Receipts);
        Assert.Equal(Enumerable.Range(1, 8).Select(account => jobs.Where(p => p.Account == account).Sum(p => p.Cents)), stored.Balances);
        await AssertReserved(hosts[1], 0, ct);
    }

    private async Task DrainWithVerifiedStopsAsync(IHost[] hosts, WorkflowInstanceHandle<int>[] handles,
        BankLedger ledger, HashSet<LeaseProtectionToken> confirmed, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(50);
        while (DateTimeOffset.UtcNow < until)
        {
            await foreach (var lease in Diagnostics(hosts[2]).EnumerateOutstandingAsync(ct))
            {
                if (lease.Status != DurableResourceLeaseObligationStatus.Quarantined || confirmed.Contains(lease.ProtectionToken))
                    continue;
                // In these tests all token-bound SQL work executes in this ledger. Leave() runs only
                // after the transaction and connection are disposed. No elapsed-time stop proof.
                if (!ledger.IsSettled(lease.ProtectionToken)) continue;
                var result = await Recovery(hosts[confirmed.Count % 3]).ConfirmProtectedWorkStoppedAsync(
                    lease.ProtectionToken, StopConfirmationId.Create($"settled-{confirmed.Count}"), ct);
                Assert.True(result is ProtectedWorkStopConfirmationStatus.Released or ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                    $"Confirmation of settled lease returned {result}.");
                confirmed.Add(lease.ProtectionToken);
            }
            var allTerminal = true;
            foreach (var handle in handles)
                allTerminal &= (await handle.GetSnapshotAsync(ct)).CompletedAt is not null;
            if (allTerminal)
            {
                var pools = await hosts[0].Services.GetRequiredService<IDurableResourcePoolManagement>().ListAsync(ct);
                if (pools.All(pool => pool.ReservedUnits == 0)) return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, ct);
        }

        Assert.Fail(await Describe(hosts[2], handles, ledger, ct));
    }
}
