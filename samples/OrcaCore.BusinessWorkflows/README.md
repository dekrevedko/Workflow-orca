# Invoice matching and document approval

Run one batch from the repository root with the pinned .NET SDK. The first
command runs entirely in memory. The other three require Docker with Linux
containers and start a disposable PostgreSQL 17.10 database.

```powershell
$project = 'samples/OrcaCore.BusinessWorkflows'
dotnet run --project $project -c Release -- Ephemeral
dotnet run --project $project -c Release -- Durable
dotnet run --project $project -c Release -- Dag
dotnet run --project $project -c Release -- Document
```

Each command prints JSON records prefixed with `BUSINESS`. Look for the last
`passed` record and a zero exit code. Optional arguments after the scenario
set the minimum number of batches (1–1000) and minimum load minutes (0–720).
For example, `-- Durable 2 1` runs at least two complete batches and at least
one minute of load. The [package driver](../../eng/qualification/BusinessWorkflows/README.md)
compiles these same C# files against a verified archive and checks the run
independently. Use it for release experiments.

## Invoice matching

[Three-way matching](https://learn.microsoft.com/en-us/dynamics365/finance/accounts-payable/accounts-payable-invoice-matching)
compares invoice prices to a purchase order and billed quantities to receipts.
This example uses synthetic data, integer amounts and zero tolerance.
The source documents are embedded in each input. No money changes hands.

Read [the two invoice definitions](InvoiceWorkflows.cs) alongside
[the step bodies](InvoiceSteps.cs). Each batch starts four invoices together.

| Input | Expected total | Payment term iterations | Expected outcome |
| --- | ---: | ---: | --- |
| Matching invoice, first lookup times out | 1,560 | 0 | Matched after retry |
| Price discrepancy on line 5 | 1,562 | 1 | Dispute |
| Short delivery on line 7 | 1,560 | 2 | Dispute |
| Missing receipt attachment and unavailable screening | 7,800 | 3 | Hold |

1. Load the order with a two-attempt policy. Fork into order and receipt
   checks, delay the order branch and join both results in declaration order.
2. Check price, quantity and extended amount in that order on each of 12
   lines, with at most four item paths at once. Check indices, the three-step
   trace and totals when the items join.
3. Draft a debit followed by a credit for each line. The C# authoring loop
   emits **24 consecutive workflow steps**. Each pair must balance, and the
   final debit and credit totals must match the parallel calculation.
4. Route discrepancies, loop through payment terms, then wait on a timer.
   Inspect every attachment and join both screening branches, including
   expected failures. Only a missing evidence failure can trigger a hold.

| Mode | Additional behavior |
| --- | --- |
| `Ephemeral` | Preview with a two-slot transient reader pool and typed output. After load, cancel a parked instance and check wait expiry, workflow deadline and step timeout separately. |
| `Durable` | Require a ledger lease to register the review, release it, publish a correlated event and verify dispatch. Close an accounting period after each batch. |
| `Dag` | Run durable reconciliation and credit checking as siblings. The filing node requires both results. The held invoice also fails the credit limit, so the join must retain three reasons. |

[InvoiceBoundaries.cs](InvoiceBoundaries.cs) defines both the DAG and the
long-lived accounting workflow. A direct approval wakes the first wait.
A typed confirmation resumes a step. The controller and treasury then wait
on the same event contract with separate keys on one instance. The driver
observes both waits before sending concurrent replies, repeats each event ID
and requires duplicate detection. After both signoffs, `ContinueAsNew`
must expose the next period on the same handle. The driver cancels that
period after the final batch and verifies termination.

## Document approval and subscriber delivery

Read [the DAG and subscriptions](DocumentWorkflows.cs), [review policy](Contracts.cs)
and [synthetic transport](ReviewBus.cs). The three independent checks and the
single decision follow the [parallel gateway pattern](https://docs.camunda.io/docs/components/modeler/bpmn/parallel-gateways/).
Each batch submits four documents concurrently. The controller resubmits every
DAG start with the same key and verifies the run identity.

| Document | Amount | Restricted | Signed | Expected decision |
| --- | ---: | --- | --- | --- |
| Within authority | 5,000 | No | Yes | Approved |
| Above authority | 5,001 | No | Yes | Declined |
| Restricted content | 120 | Yes | Yes | Blocked |
| Unsigned | 100 | No | No | Needs signature |

## Event sequence

1. Three independent durable DAG children publish typed review requests and
   wait for their own responses. The manager, compliance and signature checks
   run on a separate ephemeral engine with 240, 120 and 40 ms timers.
2. The synthetic transport returns a retryable connection failure before
   accepting the first document's manager request. The durable outbox must
   retry. The callback client submits the three responses concurrently with
   0, 25 or 50 ms of deterministic network delay. It replays every event ID
   and expects a duplicate disposition.
3. A fourth node joins the three results. It checks document and reviewer
   identity, applies the approval policy and publishes a decision. The sink
   uses a PostgreSQL primary key on document ID and a unique event ID. It
   withholds the first approved decision's acknowledgement **after commit**.
   The retry must increment the delivery count without changing the outcome
   or creating a second business effect.
4. Two subscriber workflows register before the batch closes. A correlated
   command activates audit. One definition fan-out event carries the stored
   decisions to both subscribers. The notification workflow activates only
   after audit completes, exercising buffered delivery. Both subscriber IDs
   must match the original fan-out snapshot and both inbox targets must reach
   `Applied`. Repeating the fan-out must return a duplicate.

This uses real workflow waits, PostgreSQL, callbacks, inbox records and outbox
retries. People, policy checks and network faults are simulated. The document
table shares the disposable server with Orca and uses a separate transaction.
The checks cover this workload in one application process. They do not establish
external broker delivery, production compliance, process recovery or capacity.
