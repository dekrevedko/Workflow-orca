using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;


namespace OrcaCore.Integration.Tests.RealWorld;

[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class PaymentRecoveryTests(JobDatabase database) : IClassFixture<JobDatabase>
{
    private static readonly WorkflowEventContract<int> Payment =
        WorkflowEventContract<int>.Create(EventName.Create("settlement-received"), EventContractVersion.Initial);

    private static readonly WorkflowEventContract<int> Adjustment =
        WorkflowEventContract<int>.Create(EventName.Create("settlement-adjusted"), EventContractVersion.Initial);

    public sealed record Settlement(string Reference, int Amount = 0, int Period = 1);

    public sealed class ReceiptJournal
    {
        public ConcurrentQueue<(string Reference, string Operation, int Attempt, int? Amount)> Attempts { get; } = new();
        public bool FailFirst { get; init; }
    }

    public sealed class PostSettlement(ReceiptJournal journal) : IStep<Settlement>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Settlement> context, CancellationToken token)
        {
            var amount = context.ResumedEvent?.GetPayload(Payment);
            journal.Attempts.Enqueue((context.State.Reference, context.Execution.OperationId.Value,
                context.Execution.AttemptNumber, amount));
            if (journal.FailFirst && context.Execution.AttemptNumber == 1)
                throw new IOException("Payment ledger temporarily unavailable.");
            if (journal.FailFirst && amount is null)
                amount = journal.Attempts.First(a => a.Operation == context.Execution.OperationId.Value).Amount;
            if (amount is null)
                throw new InvalidOperationException("The settlement amount is missing.");
            context.ReplaceState(context.State with { Amount = amount.Value });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    public sealed class DynamicPaymentWait : IStep<Settlement>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Settlement> context, CancellationToken token)
        {
            context.ReplaceState(context.State with { Period = 2 });
            return ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent<int>(Payment,
                CorrelationId.Create(context.State.Reference)));
        }
    }

    public sealed class PostAdjustment : IStep<Settlement>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Settlement> context, CancellationToken token)
        {
            var amount = context.ResumedEvent?.GetPayload(Adjustment)
                ?? throw new InvalidOperationException("Adjustment event missing.");
            context.ReplaceState(context.State with { Amount = context.State.Amount + amount });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static Action<IServiceCollection> Configure(ReceiptJournal journal) => services =>
    {
        services.AddSingleton(journal);
        services.AddTransient<PostSettlement>();
        services.AddTransient<PostAdjustment>();
        services.AddOrcaCoreEventReader(Payment);
        services.AddTransient<DynamicPaymentWait>();
    };

    private static CancellationTokenSource Budget()
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(35));
        return budget;
    }

    private static WorkflowInboundEvent<int> Event(
        WorkflowEventContract<int> contract, string reference, string eventId, int amount, WorkflowEventRoute route) =>
        WorkflowInboundEvent<int>.Create(contract, EventId.Create(eventId), CorrelationId.Create(reference),
            null, DateTimeOffset.UtcNow, route, amount);

    private static async Task Deliver(IHost host, WorkflowInboundEvent<int> message, CancellationToken token)
    {
        var acceptance = await host.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(message, token);
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(acceptance);
    }

    private static async Task<WorkflowInstanceSnapshot> Observe(WorkflowInstanceHandle handle,
        Func<WorkflowInstanceSnapshot, bool> predicate, CancellationToken token)
    {
        while (true)
        {
            var snapshot = await handle.GetSnapshotAsync(token);
            if (predicate(snapshot) || snapshot.CompletedAt is not null) return snapshot;
            await Task.Delay(TimeSpan.FromMilliseconds(30), TimeProvider.System, token);
        }
    }

    [Fact]
    public async Task SettlementRetryReconcilesReceiptWithoutReplayingConsumedEvent()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal { FailFirst = true };
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .Then<PostSettlement>().WithRetry(3)
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "retail-1", "retail-1", ct);
        await Deliver(second, Event(Payment, "retail-1", "retail-payment", 2450,
            new WorkflowEventRoute.Direct(instance.InstanceId)), ct);
        var terminal = await Observe(instance, _ => false, ct);
        Assert.True(terminal.Status == WorkflowInstanceStatus.Completed,
            $"Terminal {terminal.Status}: {terminal.Failure?.Code} {terminal.Failure?.Message}; attempts: {string.Join(", ", journal.Attempts.Select(a => $"{a.Attempt}:{a.Amount?.ToString() ?? "<missing>"}"))}");
        Assert.Equal(2450, await instance.WaitForOutputAsync(ct));
        var attempts = journal.Attempts.ToArray();
        Assert.Equal(new[] { 1, 2 }, attempts.Select(a => a.Attempt).Distinct().Order());
        Assert.Contains(attempts, a => a.Attempt == 1 && a.Amount == 2450);
        Assert.All(attempts.Where(a => a.Attempt == 2), a => Assert.Null(a.Amount));
        Assert.Single(attempts.Select(a => a.Operation).Distinct());
    }

    [Fact]
    [Trait("AC", "DR-AC-013")]
    public async Task DynamicBankWaitPreservesStateAndTypedPaymentAcrossReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Then<DynamicPaymentWait>()
            .Then<PostSettlement>()
            .End(s => s.Value).Build();
        await using var cluster = new RecoveryWorkers<string, Settlement>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "dynamic-1", "dynamic-1", ct);
        var parked = await Observe(instance, snapshot => snapshot.Status == WorkflowInstanceStatus.Waiting, ct);
        Assert.Equal(WorkflowInstanceStatus.Waiting, parked.Status);
        var wait = Assert.Single(parked.ActiveWaits);
        Assert.Equal(Payment, wait.EventContract);
        Assert.Equal(CorrelationId.Create("dynamic-1"), wait.CorrelationId);
        Assert.Equal(2, (await instance.GetStateAsync<Settlement>(ct)).Period);
        await cluster.RemoveAsync(first);
        var receiver = await cluster.AddAsync(ct, configureIngress: services => services.AddOrcaCoreEventReader(Payment));
        await Deliver(receiver, Event(Payment, "dynamic-1", "dynamic-paid", 3150,
            new WorkflowEventRoute.Direct(instance.InstanceId)), ct);
        var replacement = await cluster.AddAsync(ct);
        var resumed = await cluster.ReopenAsync(replacement, instance.InstanceId, ct);
        Assert.Equal(new Settlement("dynamic-1", 3150, 2), await resumed.WaitForOutputAsync(ct));
        Assert.Single(journal.Attempts.Select(attempt => attempt.Operation).Distinct());
    }

    [Fact]
    public async Task OutOfOrderAdjustmentAndPaymentConserveInvoiceTotal()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .Then<PostSettlement>()
            .Wait(Adjustment, s => CorrelationId.Create(s.Value.Reference))
            .Then<PostAdjustment>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "adjusted-1", "adjusted-1", ct);
        await Deliver(second, Event(Adjustment, "adjusted-1", "refund-arrived-early", -800,
            new WorkflowEventRoute.Direct(instance.InstanceId)), ct);
        await Deliver(first, Event(Payment, "adjusted-1", "original-posting", 5000,
            new WorkflowEventRoute.Direct(instance.InstanceId)), ct);
        Assert.Equal(4200, await instance.WaitForOutputAsync(ct));
        Assert.Single(journal.Attempts.Select(attempt => attempt.Operation).Distinct());
    }

    [Fact]
    public async Task OfflineBatchOfCorrelationPaymentsResumesOnlyMatchingAccounts()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .Then<PostSettlement>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var accounts = new List<WorkflowInstanceHandle<int>>();
        for (var i = 0; i < 24; ++i)
            accounts.Add(await cluster.StartAsync(first, $"offline-{i}", $"offline-{i}", ct));
        await cluster.RemoveAsync(first);
        var receiver1 = await cluster.AddAsync(ct, configureIngress: services => services.AddOrcaCoreEventReader(Payment));
        var receiver2 = await cluster.AddAsync(ct, configureIngress: services => services.AddOrcaCoreEventReader(Payment));
        var senders = new[] { receiver1, receiver2 };
        await Task.WhenAll(Enumerable.Range(0, accounts.Count).Reverse().Select(i =>
            Deliver(senders[i % 2], Event(Payment, $"offline-{i}", $"offline-payment-{i}", 1000 + i,
                new WorkflowEventRoute.Correlation(definition.DefinitionId)), ct)));
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var outputs = await Task.WhenAll(accounts.Select(async (account, i) =>
            await (await cluster.ReopenAsync(i % 2 == 0 ? replacement : peer, account.InstanceId, ct))
                .WaitForOutputAsync(ct)));
        Assert.Equal(Enumerable.Range(1000, accounts.Count), outputs);
        Assert.Equal(accounts.Count, journal.Attempts.Select(a => a.Reference).Distinct().Count());
    }

    [Fact]
    public async Task CancellingOneObserverDoesNotCancelPendingPayroll()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .Then<PostSettlement>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "payroll-late", "payroll-late", ct);
        var remote = await cluster.ReopenAsync(second, instance.InstanceId, ct);
        using var observer = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await instance.WaitForOutputAsync(observer.Token));
        Assert.Equal(WorkflowInstanceStatus.Waiting, (await remote.GetSnapshotAsync(ct)).Status);
        await Deliver(second, Event(Payment, "payroll-late", "payroll-bank", 9000,
            new WorkflowEventRoute.Direct(instance.InstanceId)), ct);
        Assert.Equal(9000, await remote.WaitForOutputAsync(ct));
    }

    [Fact]
    [Trait("AC", "AC-505")]
    public async Task TerminatedInvoiceRejectsLatePaymentAndReleasesCorrelation()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .Then<PostSettlement>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var invoice = await cluster.StartAsync(first, "renewed-invoice", "original-invoice", ct);
        var remote = await cluster.ReopenAsync(second, invoice.InstanceId, ct);
        Assert.Equal(WorkflowTerminationStatus.Terminated, await remote.TerminateAsync(ct));
        var terminal = await invoice.GetSnapshotAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.Terminated, terminal.Status);
        Assert.Empty(terminal.ActiveWaits);
        var ingress = first.Services.GetRequiredService<IWorkflowEventIngress>();
        Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(await ingress.AcceptAsync(
            Event(Payment, "renewed-invoice", "late-old-invoice", 400,
                new WorkflowEventRoute.Direct(invoice.InstanceId)), ct));
        var corrected = await cluster.StartAsync(second, "renewed-invoice", "corrected-invoice", ct);
        await Deliver(first, Event(Payment, "renewed-invoice", "corrected-paid", 500,
            new WorkflowEventRoute.Correlation(definition.DefinitionId)), ct);
        Assert.Equal(500, await corrected.WaitForOutputAsync(ct));
        Assert.Single(journal.Attempts.Select(attempt => attempt.Operation).Distinct());
    }

    [Fact]
    [Trait("AC", "DR-AC-020")]
    public async Task ExpiredPaymentWaitCannotConsumeSubsequentInvoicePayment()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference), TimeSpan.FromSeconds(2))
            .Then<PostSettlement>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var original = await cluster.StartAsync(first, "expiry-invoice", "expired-invoice", ct);
        await cluster.RemoveAsync(first);
        var remote = await cluster.ReopenAsync(second, original.InstanceId, ct);
        var expired = await Observe(remote, _ => false, ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, expired.Status);
        Assert.Equal("WF-WAIT-TIMEOUT", expired.Failure?.Code);
        Assert.Empty(expired.ActiveWaits);
        var replacement = await cluster.StartAsync(second, "expiry-invoice", "replacement-invoice", ct);
        await Deliver(second, Event(Payment, "expiry-invoice", "only-new-payment", 640,
            new WorkflowEventRoute.Correlation(definition.DefinitionId)), ct);
        Assert.Equal(640, await replacement.WaitForOutputAsync(ct));
        Assert.Single(journal.Attempts.Select(attempt => attempt.Operation).Distinct());
    }

    [Fact]
    [Trait("KnownIssue", "108")]
    public async Task ExpiredBankApprovalIdentifiesTheExactAuthoredWaitInPublicFailure()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Delay(TimeSpan.FromMilliseconds(200))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference), TimeSpan.FromSeconds(2))
            .Then<PostSettlement>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "approval-provenance", "approval-provenance", ct);
        var waiting = await Observe(instance, s => s.ActiveWaits.Count == 1, ct);
        var authored = Assert.Single(waiting.ActiveWaits).AuthoredLocation;
        await cluster.RemoveAsync(first);
        var replacement = await cluster.ReopenAsync(second, instance.InstanceId, ct);
        var failed = await Observe(replacement, _ => false, ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, failed.Status);
        var failure = Assert.IsType<WorkflowFailure>(failed.Failure);
        Assert.Equal("WF-WAIT-TIMEOUT", failure.Code);
        Assert.Equal(authored.Value, failure.AuthoredLocation.Value);
        var unavailable = Assert.IsType<WorkflowOutputResult<int>.Unavailable>(await replacement.GetOutputAsync(ct));
        Assert.Equal(authored.Value, unavailable.Failure?.AuthoredLocation.Value);
    }

    [Fact]
    public async Task ConcurrentCancellationOfPendingInvoicesElectsOneRequest()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .Then<PostSettlement>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var third = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(first, "duplicate-cancel", "duplicate-cancel", ct);
        var other = await cluster.ReopenAsync(second, instance.InstanceId, ct);
        var observer = await cluster.ReopenAsync(third, instance.InstanceId, ct);
        var statuses = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            new[] { instance, other, observer }[i % 3].RequestCancellationAsync(ct).AsTask()));
        Assert.Single(statuses, status => status == WorkflowCancellationRequestStatus.Requested);
        Assert.Equal(WorkflowInstanceStatus.Cancelled, (await Observe(instance, _ => false, ct)).Status);
        Assert.Empty(journal.Attempts);
    }

    [Fact]
    public async Task VersionedPaymentWaitSnapshotsNeverLoseDeadlineOrContractUnderIngressLoad()
    {
        using var budget = Budget();
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = budget.Token;
        var contract = WorkflowEventContract<int>.Create(EventName.Create("versioned-bank-payment"), new EventContractVersion(2));
        var definition = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => reference)
            .Wait(contract, s => CorrelationId.Create(s.Value), TimeSpan.FromSeconds(20))
            .End(s => s.Value).Build();
        await using var cluster = new RecoveryWorkers<string, string>(database, definition);
        var first = await cluster.AddAsync(ct);
        var second = await cluster.AddAsync(ct);
        var third = await cluster.AddAsync(ct);
        const int size = 24;
        var instances = new List<WorkflowInstanceHandle<string>>();
        for (var i = 0; i < size; i++)
            instances.Add(await cluster.StartAsync(first, $"versioned-{i}", $"versioned-{i}", ct));
        var remote = await Task.WhenAll(instances.Select(instance => cluster.ReopenAsync(second, instance.InstanceId, ct)));
        var snapshots = new ConcurrentQueue<ActiveWaitSnapshot>();
        var readersReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeReaders = 0;
        var readers = remote.Select(async instance =>
        {
            var ready = false;
            do
            {
                var snapshot = await instance.GetSnapshotAsync(ct);
                foreach (var wait in snapshot.ActiveWaits)
                    snapshots.Enqueue(wait);
                if (!ready)
                {
                    ready = true;
                    if (Interlocked.Increment(ref activeReaders) == size) readersReady.TrySetResult();
                }
                if (snapshot.CompletedAt is not null) return;
                await Task.Delay(TimeSpan.FromMilliseconds(5), TimeProvider.System, ct);
            } while (true);
        }).ToArray();
        await readersReady.Task.WaitAsync(ct);
        var writers = Task.WhenAll(instances.Select((instance, i) =>
            Deliver(third, Event(contract, $"versioned-{i}", $"versioned-payment-{i}", 100 + i,
                new WorkflowEventRoute.Direct(instance.InstanceId)), ct)));
        await writers;
        await Task.WhenAll(readers);
        Assert.NotEmpty(snapshots);
        Assert.All(snapshots, wait =>
        {
            Assert.Equal(contract, wait.EventContract);
            Assert.NotNull(wait.Deadline);
        });
        Assert.All(await Task.WhenAll(remote.Select(instance => instance.WaitForOutputAsync(ct).AsTask())), value =>
            Assert.StartsWith("versioned-", value));
    }

    public sealed class ImportGate
    {
        public TaskCompletionSource EightEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int entered;
        public bool Block { get; init; }

        public async ValueTask EnterAsync(CancellationToken token)
        {
            if (!Block) return;
            if (Interlocked.Increment(ref entered) >= 8) EightEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, token);
        }
    }

    public sealed class SettleImport(ImportGate gate) : IStep<Settlement>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Settlement> context, CancellationToken token)
        {
            await gate.EnterAsync(token);
            context.ReplaceState(context.State with { Amount = 100 });
            return new StepResult.Completed();
        }
    }

    [Fact]
    [Trait("KnownIssue", "116")]
    [Trait("AC", "DR-AC-011")]
    public async Task ContinuationDrainDeadlineReleasesClaimedButUnenteredInvoiceImports()
    {
        using var budget = Budget();
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        var ct = budget.Token;
        var gate = new ImportGate { Block = true };
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .Then<SettleImport>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, services =>
            services.AddSingleton(gate).AddTransient<SettleImport>());
        var first = await cluster.AddAsync(ct);
        const int size = 20;
        var invoices = new List<WorkflowInstanceHandle<int>>();
        for (var i = 0; i < size; i++)
            invoices.Add(await cluster.StartAsync(first, $"import-{i}", $"import-{i}", ct));
        await cluster.RemoveAsync(first);
        var receiver = await cluster.AddAsync(ct, configureIngress: services => services.AddOrcaCoreEventReader(Payment));
        await Task.WhenAll(invoices.Select((invoice, i) =>
            Deliver(receiver, Event(Payment, $"import-{i}", $"import-receipt-{i}", 100,
                new WorkflowEventRoute.Direct(invoice.InstanceId)), ct)));

        var blocked = await cluster.AddAsync(ct);
        await gate.EightEntered.Task.WaitAsync(ct);
        var ids = invoices.Select(invoice => invoice.InstanceId.Value).ToArray();
        var before = await Claimed();
        // Claim only the eight occupied workers. Twelve imports stay unleased.
        Assert.Equal(8, before);
        // The default 25-second drain cancels blocked steps before conditional cleanup.
        await cluster.RemoveAsync(blocked, TimeSpan.FromSeconds(40));
        var stranded = await Claimed();

        await using var replacement = new RecoveryWorkers<string, int>(database, definition, services =>
            services.AddSingleton(new ImportGate()).AddTransient<SettleImport>());
        var peer = await replacement.AddAsync(ct);
        await replacement.AddAsync(ct);
        Assert.Equal(0, stranded);
        foreach (var invoice in invoices)
        {
            var remote = await replacement.ReopenAsync(peer, invoice.InstanceId, ct);
            Assert.Equal(100, await remote.WaitForOutputAsync(ct));
            Assert.Equal(WorkflowInstanceStatus.Completed, (await remote.GetSnapshotAsync(ct)).Status);
        }

        async Task<int> Claimed()
        {
            await using var query = database.Data.CreateCommand(
                "SELECT count(DISTINCT instance_id) FROM orcacore_outbox WHERE kind='continue' AND state='Claimed' AND instance_id=ANY($1)");
            query.Parameters.AddWithValue(ids);
            return checked((int)(long)(await query.ExecuteScalarAsync(ct))!);
        }
    }

    [Fact]
    public async Task DynamicTypedInvoiceLineWaitsResumeTheirOwnItemsAcrossReplacement()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement[]>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Settlement[]>(lines => lines)
            .ForEach<Settlement, Settlement, int>(s => s.Value, ForEachOptions.Create(8, 4),
                item => item.Item, body => body.Then<DynamicPaymentWait>().Then<PostSettlement>()
                    .Return(s => s.Value.Amount))
            .WhenAll((state, results) => state.Value.Select((line, index) =>
                line with { Amount = results[index].Result }).ToArray())
            .End(s => s.Value).Build();
        await using var cluster = new RecoveryWorkers<Settlement[], Settlement[]>(database, definition, Configure(journal));
        var original = await cluster.AddAsync(ct);
        var lines = Enumerable.Range(0, 4).Select(i => new Settlement($"dynamic-line-{i}")).ToArray();
        var instance = await cluster.StartAsync(original, lines, "dynamic-line-batch", ct);
        var waiting = await Observe(instance, s => s.ActiveWaits.Count == lines.Length, ct);
        Assert.Equal(lines.Length, waiting.ActiveWaits.Count);
        await cluster.RemoveAsync(original);
        var receiver = await cluster.AddAsync(ct, configureIngress: services => services.AddOrcaCoreEventReader(Payment));
        foreach (var line in lines.Reverse())
        {
            var index = Array.IndexOf(lines, line);
            await Deliver(receiver, Event(Payment, line.Reference, $"dynamic-line-payment-{index}", 100 + index,
                new WorkflowEventRoute.Direct(instance.InstanceId)), ct);
        }
        var replacement = await cluster.AddAsync(ct);
        var peer = await cluster.AddAsync(ct);
        var resumed = await cluster.ReopenAsync(peer, instance.InstanceId, ct);
        var output = await resumed.WaitForOutputAsync(ct);
        Assert.Equal(Enumerable.Range(100, lines.Length), output.Select(line => line.Amount));
        Assert.Equal(lines.Length, journal.Attempts.Select(attempt => attempt.Operation).Distinct().Count());
        Assert.All(journal.Attempts, attempt => Assert.Equal(100 + Array.FindIndex(lines, line =>
            line.Reference == attempt.Reference), attempt.Amount));
    }

    [Fact]
    public async Task PaymentEnvelopeSurvivesEmptyConditionalBeforeFirstBusinessStep()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .If(_ => true, _ => { })
            .Then<PostSettlement>()
            .End(s => s.Value.Amount).Build();
        await using var cluster = new RecoveryWorkers<string, int>(database, definition, Configure(journal));
        var original = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(original, "conditional-payment", "conditional-payment", ct);
        await cluster.RemoveAsync(original);
        var receiver = await cluster.AddAsync(ct, configureIngress: services => services.AddOrcaCoreEventReader(Payment));
        await Deliver(receiver, Event(Payment, "conditional-payment", "conditional-paid", 910,
            new WorkflowEventRoute.Direct(instance.InstanceId)), ct);
        var replacement = await cluster.AddAsync(ct);
        var reopened = await cluster.ReopenAsync(replacement, instance.InstanceId, ct);
        Assert.Equal(910, await reopened.WaitForOutputAsync(ct));
        Assert.Contains(journal.Attempts, attempt => attempt.Amount == 910);
    }

    [Fact]
    public async Task PaymentEnvelopeSurvivesPureParallelProjectionBeforeFirstBusinessStep()
    {
        using var budget = Budget();
        var ct = budget.Token;
        var journal = new ReceiptJournal();
        var definition = Workflow.Durable<Settlement>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(reference => new Settlement(reference))
            .Wait(Payment, s => CorrelationId.Create(s.Value.Reference))
            .Parallel<int>(parallel => parallel
                .Branch<Settlement>(AuthoredBranchId.Create("tax"), s => s.Value,
                    branch => branch.Return(_ => 1))
                .Branch<Settlement>(AuthoredBranchId.Create("fee"), s => s.Value,
                    branch => branch.Return(_ => 2)))
            .WhenAll((state, results) => state.Value with { Period = results.Sum(result => result.Result) })
            .Then<PostSettlement>()
            .End(s => s.Value).Build();
        await using var cluster = new RecoveryWorkers<string, Settlement>(database, definition, Configure(journal));
        var original = await cluster.AddAsync(ct);
        var instance = await cluster.StartAsync(original, "projection-payment", "projection-payment", ct);
        var receiver = await cluster.AddAsync(ct, configureIngress: services => services.AddOrcaCoreEventReader(Payment));
        await Deliver(receiver, Event(Payment, "projection-payment", "projection-paid", 840,
            new WorkflowEventRoute.Direct(instance.InstanceId)), ct);
        Assert.Equal(new Settlement("projection-payment", 840, 3), await instance.WaitForOutputAsync(ct));
    }
}
