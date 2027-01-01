# Why a posting can enter twice

The [SQL Server renewal investigation](owner-renewal-follow-up.md) found a
posting with two confirmed entries where one was expected on `14827d20`.
There was no renewal attempt in that run. The trace lacked the attempt
numbers and transaction outcomes needed to identify the cause. A second
entry alone cannot tell us whether money moved twice. Keep the original
contention assertion and the qualification finding open.

## Reproducing the distinction

[DistributedBankReplayEvidence](../../../../tests/OrcaCore.ProviderCertification/DistributedResourceCertification.cs)
runs three postings against each real database. Each uses the job ID as a
unique receipt key and writes the receipt and balance in one transaction.
The faults are injected explicitly.

| Failure | Attempts | First transaction | Second transaction |
|---|---|---|---|
| Roll back after changing the balance | 1, 2 | Rolled back | Committed |
| Throw after committing the business transaction | 1, 2 | Committed | Receipt already exists |
| Reject the first workflow completion append before storage | 1, 1 | Committed | Receipt already exists |

In the third case the step returned successfully but the workflow could
not record that result. [The driver](../../../../src/OrcaCore.Engine.Durable/Driver/DurableDriveVisit.cs)
can retry the conflict within the same visit. Both providers exercised that
path during test development. A separate three-host SQL Server run replayed
on another worker. The check uses distinct dispatch IDs with the same
operation, attempt and generation so it covers either schedule.

The three postings must produce six confirmed entries,
one rollback, two duplicate submissions handled by the receipt check, three
receipts, correct balances and no outstanding waits. Each workflow must have
one step completion and one successful terminal event. Ordinary admission
limits starts and concurrency. The application enforces the single posting.

An early SQL Server run of the new test observed seven charges for six
confirmed entries. That run only checked the count and cannot identify the
extra authorization. The replay test now compares the complete sequence
of charge timestamps, sorted with duplicates retained, against the recorded
admission times. Any charge beyond six must correspond to a frozen, expired
dispatch without entry or return, with a replacement for the same operation
and attempt. The withdrawal metric must reconcile with that count.

In separate SQL Server diagnostic builds, delaying the first admission
reply by 1.3 seconds still produced six charges. Delaying the admission
reply after the forced completion conflict by the same amount produced
eight charges and two proven withdrawals. Both runs had exactly six body
entries. This demonstrates the accounting check under a delayed reply.
It cannot attribute both withdrawals to the one injected delay.

## Investigation runs

On SQL Server, 16 fresh 16-job first waves exercised the original delays.
Five more waves moved transaction delays close to the one-second activity
check. Across all 336 jobs there were 378 calls, 42 planned rollbacks,
336 recorded completions and zero duplicate submissions or extra entries.
A separate wave with all three injected faults produced 21 calls, three
rollbacks including two planned ones, two duplicate submissions, one
completion conflict and 16 completions. These instrumented first waves
supplement the full 64-job contention test. They do not establish which
fault, if any, occurred in the historical run.

On recurrence, retain the failing test output. Compare each dispatch's
attempt, operation, return and expiry with the body calls, transaction
outcomes and exception types printed for that job. Check the business
receipt and balance before drawing conclusions about a duplicate effect.
An exception alone can leave the commit outcome unknown.

## Separate fairness test failure

Holding the SQL Server application lock for 1.15 seconds across the final
one-second shared turn reproduced eight calls instead of nine in
`AtomicOrdinaryDispatch`. The ninth job had an immediately due `Visit` wait
and no dispatch. The [fixture](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.Resources.cs)
now verifies those facts and rediscovery before allowing one more turn at
the same clock time. The forced delay then passed with exactly nine calls
and no remaining waits. This scheduling case does not explain an extra
confirmed entry.

## Making contention repeatable

One full SQL Server run reconciled 64 receipts, 72 entries, 72 charges,
eight rollbacks and zero duplicate submissions but failed the peak assertion.
Only three bodies overlapped. The original short transaction delays could
expire before a fourth body started. The contention fixture now holds the
first bodies at step entry until four have arrived, before opening any
business connection. The wait observes step cancellation and the workload budget. The same peak,
charge, transaction, worker participation and capacity assertions apply
throughout all four waves. The initial hold changes elapsed time, so keep
these results separate from the earlier timing observations.

In the final contention reruns both providers completed 64 postings with
72 confirmed entries, eight rollbacks, peak four, no duplicate submissions
and no outstanding waits. PostgreSQL charged 72 starts. SQL Server charged
74 and had two matching withdrawals before entry. Both three-posting replay
tests recorded six charges, one rollback and two deduplicated submissions.

The separate PostgreSQL protected transaction suite passed all 25 tests,
including 11 #77 cases and verified-stop recovery across all four waves.
These checks leave the historical ordinary entry unexplained. The remaining
qualification and endurance tasks stay open.

## Running the committed checks

Use Docker and .NET 10. Each project runs the controlled cases, the original
contention workload and the ordinary dispatch checks.

```powershell
$filter = 'FullyQualifiedName~DistributedBankReplayEvidence|FullyQualifiedName~DistributedBankContention|FullyQualifiedName~AtomicOrdinaryDispatch'
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release --filter $filter
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter $filter
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter 'FullyQualifiedName~ProtectedTransactionTests'
```
