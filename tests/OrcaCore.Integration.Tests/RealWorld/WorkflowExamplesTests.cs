using OrcaCore.Hosting;
using System.Collections.Concurrent;
using System.Diagnostics;
using OrcaCore.Abstractions.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Examples;
using OrcaCore.TestSupport;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Integration.Tests.RealWorld;

public sealed class WorkflowExamplesTests
{
    public static TheoryData<string, string> Cases => new()
    {
        { "wholesale", "9 units 2250 cents, 10 units 2250 cents" },
        { "pallets", "2 pallets, 5 loose cases" },
        { "parcel-rate", "6 kg for 630 cents" },
        { "supplier-outage", "7 confirmed, 5 backordered, 1 offline" },
        { "catalog-import", "prices 450,125, 2 rejected" },
        { "label-printer", "SHIP-B2,SHIP-A1,SHIP-C3" },
        { "checkout", "Order 291 totals 1598 cents" },
        { "quote-timeout", "backup quote 2625 cents" },
        { "pickup-expiry", "uncollected parcel: TimedOut" },
        { "cancel-export", "export Cancelled" },
        { "stock-retry", "7 units left" },
        { "customs", "release box-38" },
        { "delivery-proof", "pkg-42 signed by Lee" },
        { "lab-report", "batch-8 dispatched reports/batch-8.pdf" },
        { "cutting-station", "panels 4 + 3" },
        { "payment-reminder", "remind invoice-37" },
        { "payout", "1 transfer of 17500 cents" },
        { "payroll", "B=24000,A=100000,C=14400" },
        { "reconciliation", "short by 50 cents" },
        { "meter-rollover", "meter-9 waiting for period 2" },
        { "stop-deployment", "release Terminated" },
        { "lot-recall", "quarantine lot-6, lot-7 Waiting" },
        { "freezer-alarm", "page maintenance at store-4" },
        { "fulfillment", "ship A, hold B, hold C" }
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task RunExample(string name, string expected) =>
        Assert.Equal(expected, await RealWorldExamples.RunAsync(name, TestContext.Current.CancellationToken));

    [Fact]
    public void EachCommandHasAnExpectation() =>
        Assert.Equal(RealWorldExamples.Names.Order(), Cases.Select(row => row.Data.Item1).Order());

    [Fact]
    public async Task CheckoutRetriesReuseTheOrderAndChangedCartsConflict()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Local();
        var workflow = Registry(host).Register(Checkout.Total()).GetHandleOrThrow();
        var cart = new Checkout.Cart(2, 799);
        var key = StartIdempotencyKey.Create("checkout-291");
        var first = (await workflow.StartOrGetAsync(cart, key, ct)).GetHandleOrThrow();
        var retry = await workflow.StartOrGetAsync(cart, key, ct);
        Assert.True(Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(retry).WasExisting);
        Assert.Equal(first.InstanceId, retry.GetHandleOrThrow().InstanceId);
        Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Conflict>(
            await workflow.StartOrGetAsync(cart with { Units = 3 }, key, ct));
    }

    [Fact]
    public async Task CancellationLeavesNoExportOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = Local();
        var workflow = Registry(host).Register(CancelExport.Archive()).GetHandleOrThrow();
        var job = (await workflow.StartOrGetAsync("audit", StartIdempotencyKey.Create("export-9"), ct)).GetHandleOrThrow();
        Assert.IsType<WorkflowOutputResult<string>.Pending>(await job.GetOutputAsync(ct));
        await job.RequestCancellationAsync(ct);
        await job.WaitForSettlementAsync(ct);
        Assert.IsType<WorkflowOutputResult<string>.Unavailable>(await job.GetOutputAsync(ct));
    }

    [Fact]
    public async Task SignatureWaitSurvivesObserverCancellationAndDeduplicatesRedelivery()
    {
        using var timeout = Scenario.Budget(30);
        await WithWorker(async (services, ct) =>
        {
            var shipment = await Start(services, DeliveryProof.Delivery(), "pkg-42", "ship-42", ct);
            using var client = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = shipment.WaitForOutputAsync(client.Token);
            client.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            var registration = await DurableObservation.ReadUntilAsync(shipment,
                snapshot => snapshot.ActiveWaits.Count > 0, ct);
            Assert.Equal(WorkflowInstanceStatus.Waiting, registration.Status);
            Assert.NotNull(Assert.Single(registration.ActiveWaits).Deadline);

            var proof = WorkflowInboundEvent<DeliveryProof.Signature>.Create(DeliveryProof.Signed, EventId.Create("sig-42"),
                CorrelationId.Create("pkg-42"), null, DateTimeOffset.UtcNow,
                new WorkflowEventRoute.Direct(shipment.InstanceId), new DeliveryProof.Signature("Lee"));
            var ingress = services.GetRequiredService<IWorkflowEventIngress>();
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(proof, ct));
            Assert.IsType<WorkflowEventAcceptanceResult.Duplicate>(await ingress.AcceptAsync(proof, ct));
            Assert.Equal("Lee", (await shipment.WaitForOutputAsync(ct)).SignedBy);
            return "delivered";
        }, timeout.Token, services => services.AddTransient<DeliveryProof.RecordSignature>());
    }

    [Fact]
    public async Task LateApprovalCannotRestartATerminatedDeployment()
    {
        using var timeout = Scenario.Budget(30);
        await WithWorker(async (services, ct) =>
        {
            var release = await Start(services, StopDeployment.Deployment(), "v17", "deploy-17", ct);
            Assert.Equal(WorkflowTerminationStatus.Terminated, await release.TerminateAsync(ct));
            var late = WorkflowInboundEvent.Create(StopDeployment.Approval, EventId.Create("approve-17"),
                CorrelationId.Create("v17"), null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(release.InstanceId));
            var result = await services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(late, ct);
            Assert.IsType<WorkflowEventAcceptanceRejection.DirectInstanceTerminal>(
                Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(result).Reason);
            return "terminated";
        }, timeout.Token, services => services.AddOrcaCoreEventReader(StopDeployment.Approval));
    }

    private sealed class InterruptedBank : Payout.Bank
    {
        public int Calls { get; private set; }

        public override int Transfer(StepOperationId operation, int cents)
        {
            var amount = base.Transfer(operation, cents);
            if (++Calls == 1) throw new IOException("Payment posted but its acknowledgement was lost.");
            return amount;
        }
    }

    [Fact]
    public async Task RetriedPayoutUsesOneBusinessTransfer()
    {
        using var timeout = Scenario.Budget(30);
        var bank = new InterruptedBank();
        Assert.Equal("1 transfer of 17500 cents", await Payout.PayAsync(bank, timeout.Token));
        Assert.Equal(2, bank.Calls);
        Assert.Equal(17500, Assert.Single(bank.Transfers).Value);
    }

    private sealed class InterruptedMailbox : LabReport.LabMailbox
    {
        private readonly List<string> paths = [];
        public IReadOnlyList<string> Paths => paths;

        protected override ValueTask<WorkflowEventDispatchResult> Acknowledge(string path)
        {
            paths.Add(path);
            return paths.Count == 1
                ? ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.RetryableFailure(
                    WorkflowEventDispatchFailure.Create("ack-lost")))
                : base.Acknowledge(path);
        }
    }

    [Fact]
    public async Task ReportDeliveryTracesRetryAndSuccessOnTheSameOutboxRecord()
    {
        var dispatches = new ConcurrentQueue<(string Id, string Result)>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OrcaCoreDiagnostics.DurableSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == OrcaCoreDiagnostics.OutboxDispatchActivity &&
                    activity.GetTagItem(OrcaCoreDiagnostics.OutboxRecordIdKey) is string id &&
                    activity.GetTagItem(OrcaCoreDiagnostics.OutboxResultKey) is string result)
                    dispatches.Enqueue((id, result));
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var timeout = Scenario.Budget(30);
        var mailbox = new InterruptedMailbox();
        await LabReport.PublishAsync(mailbox, timeout.Token);
        Assert.Equal(["reports/batch-8.pdf", "reports/batch-8.pdf"], mailbox.Paths);
        Assert.Contains(dispatches.GroupBy(item => item.Id), record =>
            record.Select(item => item.Result).SequenceEqual(
                [OrcaCoreDiagnostics.RetryableDispatchResult, OrcaCoreDiagnostics.SuccessDispatchResult]));
    }
}
