# Business workflows

Start with an outcome you care about. Each guide explains the business decision, provides a command and shows what to expect. All records are synthetic. The console runs from the source checkout with .NET 10.

## Release a shipment

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world customs
```

The port sends clearance before the manifest arrives. The two records share a container number. The workflow prints `customs => release box-38`. Open the [guide](../../samples/OrcaCore.Examples/RealWorld/customs/README.md) to follow the event through the host.

## Choose a workflow

The first 24 workflows need only the SDK. Their hosts use process-local state. Run one by replacing `customs` in the command above. Use `--list` to print their names.

The last 12 jobs use [a disposable PostgreSQL database](../../samples/OrcaCore.Examples/PostgreSql/README.md). For example, run `dotnet run --project samples/OrcaCore.Examples -- --postgres clinic-slot7` to book an appointment. The small-business jobs commit one transaction. Enterprise batches divide 1,000 records into four independently committed ranges.

### In-process decisions and retries

| Business task | Run with `--real-world` | Source |
| --- | --- | --- |
| [Price a wholesale order](../../samples/OrcaCore.Examples/RealWorld/wholesale/README.md) | `wholesale` | [Wholesale.cs](../../samples/OrcaCore.Examples/RealWorld/wholesale/Wholesale.cs) |
| [Plan a warehouse pickup](../../samples/OrcaCore.Examples/RealWorld/pallets/README.md) | `pallets` | [Pallets.cs](../../samples/OrcaCore.Examples/RealWorld/pallets/Pallets.cs) |
| [Choose a parcel carrier](../../samples/OrcaCore.Examples/RealWorld/parcel-rate/README.md) | `parcel-rate` | [ParcelRate.cs](../../samples/OrcaCore.Examples/RealWorld/parcel-rate/ParcelRate.cs) |
| [Keep a partial supply promise](../../samples/OrcaCore.Examples/RealWorld/supplier-outage/README.md) | `supplier-outage` | [SupplierOutage.cs](../../samples/OrcaCore.Examples/RealWorld/supplier-outage/SupplierOutage.cs) |
| [Import valid catalogue prices](../../samples/OrcaCore.Examples/RealWorld/catalog-import/README.md) | `catalog-import` | [CatalogImport.cs](../../samples/OrcaCore.Examples/RealWorld/catalog-import/CatalogImport.cs) |
| [Share one shipping printer](../../samples/OrcaCore.Examples/RealWorld/label-printer/README.md) | `label-printer` | [LabelPrinter.cs](../../samples/OrcaCore.Examples/RealWorld/label-printer/LabelPrinter.cs) |
| [Calculate an order total](../../samples/OrcaCore.Examples/RealWorld/checkout/README.md) | `checkout` | [Checkout.cs](../../samples/OrcaCore.Examples/RealWorld/checkout/Checkout.cs) |
| [Fall back to a second quote](../../samples/OrcaCore.Examples/RealWorld/quote-timeout/README.md) | `quote-timeout` | [QuoteTimeout.cs](../../samples/OrcaCore.Examples/RealWorld/quote-timeout/QuoteTimeout.cs) |
| [Expire an unclaimed pickup](../../samples/OrcaCore.Examples/RealWorld/pickup-expiry/README.md) | `pickup-expiry` | [PickupExpiry.cs](../../samples/OrcaCore.Examples/RealWorld/pickup-expiry/PickupExpiry.cs) |
| [Withdraw a pending export](../../samples/OrcaCore.Examples/RealWorld/cancel-export/README.md) | `cancel-export` | [CancelExport.cs](../../samples/OrcaCore.Examples/RealWorld/cancel-export/CancelExport.cs) |
| [Retry a stock reservation](../../samples/OrcaCore.Examples/RealWorld/stock-retry/README.md) | `stock-retry` | [StockRetry.cs](../../samples/OrcaCore.Examples/RealWorld/stock-retry/StockRetry.cs) |

### Events, timers and DAGs

| Business task | Run with `--real-world` | Source |
| --- | --- | --- |
| [Release freight after clearance](../../samples/OrcaCore.Examples/RealWorld/customs/README.md) | `customs` | [Customs.cs](../../samples/OrcaCore.Examples/RealWorld/customs/Customs.cs) |
| [Collect proof of delivery](../../samples/OrcaCore.Examples/RealWorld/delivery-proof/README.md) | `delivery-proof` | [DeliveryProof.cs](../../samples/OrcaCore.Examples/RealWorld/delivery-proof/DeliveryProof.cs) |
| [Notify a clinic when a report is ready](../../samples/OrcaCore.Examples/RealWorld/lab-report/README.md) | `lab-report` | [LabReport.cs](../../samples/OrcaCore.Examples/RealWorld/lab-report/LabReport.cs) |
| [Schedule one laser cutter](../../samples/OrcaCore.Examples/RealWorld/cutting-station/README.md) | `cutting-station` | [CuttingStation.cs](../../samples/OrcaCore.Examples/RealWorld/cutting-station/CuttingStation.cs) |
| [Schedule an invoice reminder](../../samples/OrcaCore.Examples/RealWorld/payment-reminder/README.md) | `payment-reminder` | [PaymentReminder.cs](../../samples/OrcaCore.Examples/RealWorld/payment-reminder/PaymentReminder.cs) |
| [Pay a merchant once](../../samples/OrcaCore.Examples/RealWorld/payout/README.md) | `payout` | [Payout.cs](../../samples/OrcaCore.Examples/RealWorld/payout/Payout.cs) |
| [Prepare weekly payslips](../../samples/OrcaCore.Examples/RealWorld/payroll/README.md) | `payroll` | [Payroll.cs](../../samples/OrcaCore.Examples/RealWorld/payroll/Payroll.cs) |
| [Reconcile a till at closing](../../samples/OrcaCore.Examples/RealWorld/reconciliation/README.md) | `reconciliation` | [Reconciliation.cs](../../samples/OrcaCore.Examples/RealWorld/reconciliation/Reconciliation.cs) |
| [Close a billing period](../../samples/OrcaCore.Examples/RealWorld/meter-rollover/README.md) | `meter-rollover` | [MeterRollover.cs](../../samples/OrcaCore.Examples/RealWorld/meter-rollover/MeterRollover.cs) |
| [Withdraw a software release](../../samples/OrcaCore.Examples/RealWorld/stop-deployment/README.md) | `stop-deployment` | [StopDeployment.cs](../../samples/OrcaCore.Examples/RealWorld/stop-deployment/StopDeployment.cs) |
| [Isolate a recalled lot](../../samples/OrcaCore.Examples/RealWorld/lot-recall/README.md) | `lot-recall` | [LotRecall.cs](../../samples/OrcaCore.Examples/RealWorld/lot-recall/LotRecall.cs) |
| [Open a maintenance ticket from an alarm](../../samples/OrcaCore.Examples/RealWorld/freezer-alarm/README.md) | `freezer-alarm` | [OpenTicket.cs](../../samples/OrcaCore.Examples/RealWorld/freezer-alarm/OpenTicket.cs) |
| [Decide which orders can ship](../../samples/OrcaCore.Examples/RealWorld/fulfillment/README.md) | `fulfillment` | [Fulfillment.cs](../../samples/OrcaCore.Examples/RealWorld/fulfillment/Fulfillment.cs) |

### Small-business transactions

| Business task | Run with `--postgres` | Source |
| --- | --- | --- |
| [Build a renewal call list](../../samples/OrcaCore.Examples/PostgreSql/agency-jun01/README.md) | `agency-jun01` | [InsuranceAgencyRenewalCalls.cs](../../samples/OrcaCore.Examples/PostgreSql/agency-jun01/InsuranceAgencyRenewalCalls.cs) |
| [Fill a cancelled appointment](../../samples/OrcaCore.Examples/PostgreSql/clinic-slot7/README.md) | `clinic-slot7` | [HealthcareClinicWaitlist.cs](../../samples/OrcaCore.Examples/PostgreSql/clinic-slot7/HealthcareClinicWaitlist.cs) |
| [Request missing mortgage documents](../../samples/OrcaCore.Examples/PostgreSql/broker-file42/README.md) | `broker-file42` | [MortgageBrokerMissingDocuments.cs](../../samples/OrcaCore.Examples/PostgreSql/broker-file42/MortgageBrokerMissingDocuments.cs) |
| [Restock an online return](../../samples/OrcaCore.Examples/PostgreSql/shop-return8/README.md) | `shop-return8` | [EStoreReturnRestocking.cs](../../samples/OrcaCore.Examples/PostgreSql/shop-return8/EStoreReturnRestocking.cs) |
| [Post a client payment](../../samples/OrcaCore.Examples/PostgreSql/freelance-receipt9/README.md) | `freelance-receipt9` | [FintechInvoicePayment.cs](../../samples/OrcaCore.Examples/PostgreSql/freelance-receipt9/FintechInvoicePayment.cs) |
| [Match daily deposits](../../samples/OrcaCore.Examples/PostgreSql/shop-close-jun01/README.md) | `shop-close-jun01` | [BankDepositMatching.cs](../../samples/OrcaCore.Examples/PostgreSql/shop-close-jun01/BankDepositMatching.cs) |

### Enterprise batches

| Business task | Run with `--postgres` | Source |
| --- | --- | --- |
| [Set aside claim reserves](../../samples/OrcaCore.Examples/PostgreSql/claims-jun/README.md) | `claims-jun` | [InsuranceClaimsReserve.cs](../../samples/OrcaCore.Examples/PostgreSql/claims-jun/InsuranceClaimsReserve.cs) |
| [Prepare a billing export](../../samples/OrcaCore.Examples/PostgreSql/encounters-jun/README.md) | `encounters-jun` | [HealthcareEncounterExport.cs](../../samples/OrcaCore.Examples/PostgreSql/encounters-jun/HealthcareEncounterExport.cs) |
| [Pay tax bills from escrow](../../samples/OrcaCore.Examples/PostgreSql/escrow-jun/README.md) | `escrow-jun` | [MortgageEscrowReconciliation.cs](../../samples/OrcaCore.Examples/PostgreSql/escrow-jun/MortgageEscrowReconciliation.cs) |
| [Allocate stock to orders](../../samples/OrcaCore.Examples/PostgreSql/warehouse-jun/README.md) | `warehouse-jun` | [EStoreInventoryAllocation.cs](../../samples/OrcaCore.Examples/PostgreSql/warehouse-jun/EStoreInventoryAllocation.cs) |
| [Settle merchant card sales](../../samples/OrcaCore.Examples/PostgreSql/settlement-jun/README.md) | `settlement-jun` | [FintechMerchantSettlement.cs](../../samples/OrcaCore.Examples/PostgreSql/settlement-jun/FintechMerchantSettlement.cs) |
| [Post both legs of a transfer](../../samples/OrcaCore.Examples/PostgreSql/bank-jun/README.md) | `bank-jun` | [BankPairedLedgerPosting.cs](../../samples/OrcaCore.Examples/PostgreSql/bank-jun/BankPairedLedgerPosting.cs) |

## Next steps

[Register a durable host](durable.md) · [Explore engine basics](examples.md) · [Run the separate recovery and contention tests](../../tests/OrcaCore.Integration.Tests/RealWorld/README.md)
