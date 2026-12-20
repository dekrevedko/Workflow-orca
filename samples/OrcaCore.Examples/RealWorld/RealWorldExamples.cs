namespace OrcaCore.Examples;

public static class RealWorldExamples
{
    private static readonly Dictionary<string, Func<CancellationToken, Task<string>>> Cases = new()
    {
        ["wholesale"] = Wholesale.RunAsync,
        ["pallets"] = Pallets.RunAsync,
        ["parcel-rate"] = ParcelRate.RunAsync,
        ["supplier-outage"] = SupplierOutage.RunAsync,
        ["catalog-import"] = CatalogImport.RunAsync,
        ["label-printer"] = LabelPrinter.RunAsync,
        ["checkout"] = Checkout.RunAsync,
        ["quote-timeout"] = QuoteTimeout.RunAsync,
        ["pickup-expiry"] = PickupExpiry.RunAsync,
        ["cancel-export"] = CancelExport.RunAsync,
        ["stock-retry"] = StockRetry.RunAsync,
        ["customs"] = Customs.RunAsync,
        ["delivery-proof"] = DeliveryProof.RunAsync,
        ["lab-report"] = LabReport.RunAsync,
        ["cutting-station"] = CuttingStation.RunAsync,
        ["payment-reminder"] = PaymentReminder.RunAsync,
        ["payout"] = Payout.RunAsync,
        ["payroll"] = Payroll.RunAsync,
        ["reconciliation"] = Reconciliation.RunAsync,
        ["meter-rollover"] = MeterRollover.RunAsync,
        ["stop-deployment"] = StopDeployment.RunAsync,
        ["lot-recall"] = LotRecall.RunAsync,
        ["freezer-alarm"] = OpenTicket.RunAsync,
        ["fulfillment"] = Fulfillment.RunAsync
    };

    public static IReadOnlyCollection<string> Names => Cases.Keys;

    public static async Task<string> RunAsync(string name, CancellationToken token)
    {
        if (!Cases.TryGetValue(name, out var run))
            throw new ArgumentException($"Unknown example '{name}'. Use --list for available names.", nameof(name));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        return await run(deadline.Token);
    }
}
