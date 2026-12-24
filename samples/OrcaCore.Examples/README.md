# OrcaCore examples

Pick a business task and read the C# file beside its guide. All commands use the .NET 10 SDK from the repository root.

| Start here | What you’ll see |
| --- | --- |
| [Checkout](RealWorld/checkout/README.md) | A typed cart becomes an order total. |
| [Customs clearance](RealWorld/customs/README.md) | An early event releases the right shipment. |
| [Order fulfillment](RealWorld/fulfillment/README.md) | Stock and payment checks feed a shipping decision. |
| [Clinic waitlist](PostgreSql/clinic-slot7/README.md) | A single transaction fills an appointment. |

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world customs
```

Use `--list` to see the 24 in-process workflows or `--real-world` to run them together. Use `--postgres` to list 12 database jobs. Follow the [PostgreSQL setup](PostgreSql/README.md) before running one. Pass `--help` for all modes.

Run `dotnet run --project samples/OrcaCore.Examples -- --terminal` to [observe two resultless workflows](TerminalExample.cs). Invoice registration completes. A separate collection workflow receives a cancellation request and the example waits for its final status. See [Durable observation](../../docs/developers/durable.md#wait-for-a-final-status).

## Learn the building blocks

[Typed workflow](Basics/typed/README.md) · [Branches and batches](Basics/structured/README.md) · [Dependent nodes](Basics/dag/README.md)

## Business workflows

### In-process decisions and retries

| Business task | Run with `--real-world` | Source |
| --- | --- | --- |
| [Price a wholesale order](RealWorld/wholesale/README.md) | `wholesale` | [Wholesale.cs](RealWorld/wholesale/Wholesale.cs) |
| [Plan a warehouse pickup](RealWorld/pallets/README.md) | `pallets` | [Pallets.cs](RealWorld/pallets/Pallets.cs) |
| [Choose a parcel carrier](RealWorld/parcel-rate/README.md) | `parcel-rate` | [ParcelRate.cs](RealWorld/parcel-rate/ParcelRate.cs) |
| [Keep a partial supply promise](RealWorld/supplier-outage/README.md) | `supplier-outage` | [SupplierOutage.cs](RealWorld/supplier-outage/SupplierOutage.cs) |
| [Import valid catalogue prices](RealWorld/catalog-import/README.md) | `catalog-import` | [CatalogImport.cs](RealWorld/catalog-import/CatalogImport.cs) |
| [Share one shipping printer](RealWorld/label-printer/README.md) | `label-printer` | [LabelPrinter.cs](RealWorld/label-printer/LabelPrinter.cs) |
| [Calculate an order total](RealWorld/checkout/README.md) | `checkout` | [Checkout.cs](RealWorld/checkout/Checkout.cs) |
| [Fall back to a second quote](RealWorld/quote-timeout/README.md) | `quote-timeout` | [QuoteTimeout.cs](RealWorld/quote-timeout/QuoteTimeout.cs) |
| [Expire an unclaimed pickup](RealWorld/pickup-expiry/README.md) | `pickup-expiry` | [PickupExpiry.cs](RealWorld/pickup-expiry/PickupExpiry.cs) |
| [Withdraw a pending export](RealWorld/cancel-export/README.md) | `cancel-export` | [CancelExport.cs](RealWorld/cancel-export/CancelExport.cs) |
| [Retry a stock reservation](RealWorld/stock-retry/README.md) | `stock-retry` | [StockRetry.cs](RealWorld/stock-retry/StockRetry.cs) |

### Events, timers and DAGs

| Business task | Run with `--real-world` | Source |
| --- | --- | --- |
| [Release freight after clearance](RealWorld/customs/README.md) | `customs` | [Customs.cs](RealWorld/customs/Customs.cs) |
| [Collect proof of delivery](RealWorld/delivery-proof/README.md) | `delivery-proof` | [DeliveryProof.cs](RealWorld/delivery-proof/DeliveryProof.cs) |
| [Notify a clinic when a report is ready](RealWorld/lab-report/README.md) | `lab-report` | [LabReport.cs](RealWorld/lab-report/LabReport.cs) |
| [Schedule one laser cutter](RealWorld/cutting-station/README.md) | `cutting-station` | [CuttingStation.cs](RealWorld/cutting-station/CuttingStation.cs) |
| [Schedule an invoice reminder](RealWorld/payment-reminder/README.md) | `payment-reminder` | [PaymentReminder.cs](RealWorld/payment-reminder/PaymentReminder.cs) |
| [Pay a merchant once](RealWorld/payout/README.md) | `payout` | [Payout.cs](RealWorld/payout/Payout.cs) |
| [Prepare weekly payslips](RealWorld/payroll/README.md) | `payroll` | [Payroll.cs](RealWorld/payroll/Payroll.cs) |
| [Reconcile a till at closing](RealWorld/reconciliation/README.md) | `reconciliation` | [Reconciliation.cs](RealWorld/reconciliation/Reconciliation.cs) |
| [Close a billing period](RealWorld/meter-rollover/README.md) | `meter-rollover` | [MeterRollover.cs](RealWorld/meter-rollover/MeterRollover.cs) |
| [Withdraw a software release](RealWorld/stop-deployment/README.md) | `stop-deployment` | [StopDeployment.cs](RealWorld/stop-deployment/StopDeployment.cs) |
| [Isolate a recalled lot](RealWorld/lot-recall/README.md) | `lot-recall` | [LotRecall.cs](RealWorld/lot-recall/LotRecall.cs) |
| [Open a maintenance ticket from an alarm](RealWorld/freezer-alarm/README.md) | `freezer-alarm` | [OpenTicket.cs](RealWorld/freezer-alarm/OpenTicket.cs) |
| [Decide which orders can ship](RealWorld/fulfillment/README.md) | `fulfillment` | [Fulfillment.cs](RealWorld/fulfillment/Fulfillment.cs) |

### Small-business transactions

| Business task | Run with `--postgres` | Source |
| --- | --- | --- |
| [Build a renewal call list](PostgreSql/agency-jun01/README.md) | `agency-jun01` | [InsuranceAgencyRenewalCalls.cs](PostgreSql/agency-jun01/InsuranceAgencyRenewalCalls.cs) |
| [Fill a cancelled appointment](PostgreSql/clinic-slot7/README.md) | `clinic-slot7` | [HealthcareClinicWaitlist.cs](PostgreSql/clinic-slot7/HealthcareClinicWaitlist.cs) |
| [Request missing mortgage documents](PostgreSql/broker-file42/README.md) | `broker-file42` | [MortgageBrokerMissingDocuments.cs](PostgreSql/broker-file42/MortgageBrokerMissingDocuments.cs) |
| [Restock an online return](PostgreSql/shop-return8/README.md) | `shop-return8` | [EStoreReturnRestocking.cs](PostgreSql/shop-return8/EStoreReturnRestocking.cs) |
| [Post a client payment](PostgreSql/freelance-receipt9/README.md) | `freelance-receipt9` | [FintechInvoicePayment.cs](PostgreSql/freelance-receipt9/FintechInvoicePayment.cs) |
| [Match daily deposits](PostgreSql/shop-close-jun01/README.md) | `shop-close-jun01` | [BankDepositMatching.cs](PostgreSql/shop-close-jun01/BankDepositMatching.cs) |

### Enterprise batches

| Business task | Run with `--postgres` | Source |
| --- | --- | --- |
| [Set aside claim reserves](PostgreSql/claims-jun/README.md) | `claims-jun` | [InsuranceClaimsReserve.cs](PostgreSql/claims-jun/InsuranceClaimsReserve.cs) |
| [Prepare a billing export](PostgreSql/encounters-jun/README.md) | `encounters-jun` | [HealthcareEncounterExport.cs](PostgreSql/encounters-jun/HealthcareEncounterExport.cs) |
| [Pay tax bills from escrow](PostgreSql/escrow-jun/README.md) | `escrow-jun` | [MortgageEscrowReconciliation.cs](PostgreSql/escrow-jun/MortgageEscrowReconciliation.cs) |
| [Allocate stock to orders](PostgreSql/warehouse-jun/README.md) | `warehouse-jun` | [EStoreInventoryAllocation.cs](PostgreSql/warehouse-jun/EStoreInventoryAllocation.cs) |
| [Settle merchant card sales](PostgreSql/settlement-jun/README.md) | `settlement-jun` | [FintechMerchantSettlement.cs](PostgreSql/settlement-jun/FintechMerchantSettlement.cs) |
| [Post both legs of a transfer](PostgreSql/bank-jun/README.md) | `bank-jun` | [BankPairedLedgerPosting.cs](PostgreSql/bank-jun/BankPairedLedgerPosting.cs) |

For application hosting, see the [durable sample host](../OrcaCore.SampleHost/README.md). For fault injection and integration checks see the [test guide](../../tests/OrcaCore.Integration.Tests/RealWorld/README.md).
