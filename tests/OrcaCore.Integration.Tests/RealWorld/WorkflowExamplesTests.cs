using System.Collections.Concurrent;
using System.Diagnostics;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Examples;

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
        { "checkout", "one order for 1598 cents, changed cart rejected" },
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
        { "stop-deployment", "release Terminated, late approval rejected" },
        { "lot-recall", "quarantine lot-6, lot-7 unaffected" },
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
        await RealWorldExamples.RunAsync("lab-report", TestContext.Current.CancellationToken);
        Assert.Contains(dispatches.GroupBy(item => item.Id), record =>
            record.Select(item => item.Result).SequenceEqual(
                [OrcaCoreDiagnostics.RetryableDispatchResult, OrcaCoreDiagnostics.SuccessDispatchResult]));
    }
}
