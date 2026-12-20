# Real-world workflows and database jobs

Use the console for 24 short workflows. Use the integration project for six enterprise jobs, six small-business jobs and a worker replacement exercise. Both compile against the source checkout. For tests that combine these features under load, see [combined workflow journeys](real-world-journeys.md). All business records, amounts, thresholds and actions are illustrative. These examples contain no customer data and contact no external business systems.

## Run the series

From the repository root, use the .NET 10 SDK selected by [global.json](../../global.json). The console and its tests need no Docker daemon.

```powershell
dotnet build OrcaCore.slnx -c Release -warnaserror
dotnet run -c Release --no-build --project samples/OrcaCore.Examples -- --list
dotnet run -c Release --no-build --project samples/OrcaCore.Examples -- --real-world checkout
dotnet run -c Release --no-build --project samples/OrcaCore.Examples -- --real-world
dotnet test tests/OrcaCore.Integration.Tests -c Release --no-build --filter 'FullyQualifiedName~RealWorld.WorkflowExamplesTests'
```

For the database jobs, start Docker with Linux containers. Testcontainers starts disposable PostgreSQL 17 databases. No existing database or application connection string is used. Choose one group, one test method, or the entire series.

```powershell
dotnet test tests/OrcaCore.Integration.Tests -c Release --no-build --filter 'FullyQualifiedName~RealWorld.EnterpriseJobs'
dotnet test tests/OrcaCore.Integration.Tests -c Release --no-build --filter 'FullyQualifiedName~RealWorld.SmallBusinessJobs'
dotnet test tests/OrcaCore.Integration.Tests -c Release --no-build --filter 'FullyQualifiedName~EnterpriseJobs.MortgageEscrowReconciliation'
dotnet test tests/OrcaCore.Integration.Tests -c Release --no-build --filter 'FullyQualifiedName~RealWorld.WorkerReplacementTests'
dotnet test tests/OrcaCore.Integration.Tests -c Release --no-build --filter 'FullyQualifiedName~RealWorld'
```

## Enterprise batch jobs

A scheduler imports a fixed snapshot of 1,000 rows. A durable `ForEach` assigns four disjoint ranges of 250 to named steps with at most two active paths per workflow. Each range commits independently. A failed range can retry while committed ranges keep their results. [Enterprise SQL and assertions](../../tests/OrcaCore.Integration.Tests/RealWorld/EnterpriseJobs.cs)

| Team and job | What the job does | Expected database result |
| --- | --- | --- |
| Insurance claims • `InsuranceClaimsReserve` | Separate potential duplicates before calculating reserves | 900 reserves after a 2,500-cent deduction and 100 review items |
| Healthcare billing • `HealthcareEncounterExport` | Queue signed encounters with a payer and explain exclusions | 600 ready, 250 unsigned and 150 missing a payer |
| Mortgage servicing • `MortgageEscrowReconciliation` | Debit funded escrow accounts and queue shortages | 750 tax payments totaling 7,500,000 cents and 250 balances held for review |
| E-store warehouse • `EStoreInventoryAllocation` | Reserve units with a conditional update and create picks from returned rows | 800 picks, 200 shortages and 6,600 units accounted for |
| Fintech operations • `FintechMerchantSettlement` | Exclude reversals and aggregate gross and fees by merchant | Five merchants each net 204,750 cents across four partitions |
| Bank operations • `BankPairedLedgerPosting` | Post both legs of each transfer in one transaction | 2,000 entries, each pair sums to zero and credits total 600,500 cents |

## Small-business jobs

A staff action or daily close runs one durable step and one business transaction. Each example uses a few records that you can inspect by hand. [Small-business SQL and assertions](../../tests/OrcaCore.Integration.Tests/RealWorld/SmallBusinessJobs.cs)

| Operator and job | When to run it | Expected database result |
| --- | --- | --- |
| Insurance agent • `InsuranceAgencyRenewalCalls` | Prepare the morning call list | Only active policies 1 and 2 within the inclusive date window |
| Clinic receptionist • `HealthcareClinicWaitlist` | A slot opens after a cancellation | Client 102 takes slot 7 and clients 101 and 103 remain in line |
| Mortgage broker • `MortgageBrokerMissingDocuments` | Review file 42 after uploads | Request only the valuation. File 43 cannot satisfy file 42 |
| E-store owner • `EStoreReturnRestocking` | Inspect a returned parcel | Restock two cups and log the damaged tray separately |
| Freelancer • `FintechInvoicePayment` | Record a partial processor payment | Reduce the invoice by 20,000 cents, book 19,450 net and 550 in fees |
| Shop bookkeeper • `BankDepositMatching` | Match till closes with the bank feed by reference | Separate matched, short, missing and unknown deposits even when amounts repeat |

## What happens on a crash or duplicate submission

[JobDatabase.cs](../../tests/OrcaCore.Integration.Tests/RealWorld/JobDatabase.cs) builds a durable PostgreSQL worker and supplies the transaction boundary for all twelve jobs.

1. Two callers submit the same business batch with different workflow start keys. Both starts must be new. Their steps contend for a unique `(batch, slice)` receipt.
2. A step inserts its receipt and applies the business SQL in the same PostgreSQL transaction. On slice zero the fixture throws after the writes and before commit. Disposing the transaction rolls back the receipt and the business writes.
3. The next successful write to slice zero commits, then loses its acknowledgement. The retry reads the original operation ID and recovers its success. A different operation sees the receipt and skips that slice.
4. The tests sum the slices claimed by both callers, inspect receipt counts and query the actual business tables. A third, independently started rerun must claim zero slices and preserve those results.

The application transaction and the engine checkpoint commit separately. The receipt bridges that gap. Assign a new batch ID to a changed snapshot, keep the partition boundaries stable on retry and retain receipts for the entire replay window. The examples inject exceptions around real commits. They do not kill a database process, benchmark throughput or guarantee delivery to an external payment service.

[Worker replacement](../../tests/OrcaCore.Integration.Tests/RealWorld/WorkerReplacementTests.cs) exercises a different failure boundary. A worker parks a shipment, stops and disposes its host. An ingress-only host accepts a signature and recognizes its duplicate. A replacement worker loads the original instance from PostgreSQL, returns the signed shipment and preserves the start binding. The three hosts run sequentially within one test process.

## Console workflow map

Use a name below after `--real-world`. Each run owns a fresh host. The durable console examples use process-local storage. [Expected outputs and trace checks](../../tests/OrcaCore.Integration.Tests/RealWorld/WorkflowExamplesTests.cs) run the same [catalog](../../samples/OrcaCore.Examples/RealWorld/RealWorldExamples.cs) as the CLI.

| Example | Behavior to inspect |
| --- | --- |
| [wholesale](../../samples/OrcaCore.Examples/RealWorld/LocalOrders.cs) | Test both sides of a volume discount threshold |
| pallets | Loop over full pallets and retain the loose cases |
| parcel-rate | Compare parallel carrier prices and take the cheaper rate |
| supplier-outage | Keep confirmed stock when another branch fails |
| catalog-import | Collect valid item outputs and count rejected prices |
| label-printer | Bound concurrent label preparation with a transient pool and step throttle |
| checkout | Replay an identical request and reject a changed cart under the same key |
| [quote-timeout](../../samples/OrcaCore.Examples/RealWorld/LocalFailures.cs) | Cancel an unresponsive attempt and use the backup quote |
| pickup-expiry | Expire the entire workflow while waiting for a scan |
| cancel-export | Cancel a parked export, await physical settlement and verify no output |
| stock-retry | Discard a failed attempt's state replacement before retry |
| [customs](../../samples/OrcaCore.Examples/RealWorld/DurableEvents.cs) | Accept correlated clearance before a manifest starts |
| delivery-proof | Cancel local observation, then resume from a typed direct event and deduplicate a repeat |
| lab-report | Publish through the outbox, simulate acknowledgement loss and trace retry and success |
| stop-deployment | Terminate a release and reject late approval |
| lot-recall | Fan out a recall and match the affected lot by correlation |
| freezer-alarm | Start a maintenance ticket from an inbound alarm with `StartOrDeliver` |
| [cutting-station](../../samples/OrcaCore.Examples/RealWorld/DurableOperations.cs) | Use a capacity-one lease for two sheets |
| payment-reminder | Resume after a compressed grace period using a durable timer |
| payout | Deduplicate a simulated transfer by stable step operation ID |
| payroll | Fan out timesheets with bounded concurrency and preserve payslip order |
| reconciliation | Merge sales and refund totals and compare with the deposit |
| meter-rollover | Consume a closing event, continue as new and observe the next period's wait |
| [fulfillment](../../samples/OrcaCore.Examples/RealWorld/Fulfillment.cs) | Join stock and payment nodes in a durable DAG for paid, unpaid and short-stock orders |

For deployment and provider-specific coverage, see the [worker guide](durable.md), [broker examples](../../samples/OrcaCore.SampleHost/BrokerAdapters/README.md), [Kubernetes companion](../../eng/qualification/KubernetesCompanion/README.md) and [provider tests](../../tests/OrcaCore.Providers.SqlServer.Tests/). The jobs here use source references and synthetic fixtures. They provide no clinical, financial, compliance or release qualification.
