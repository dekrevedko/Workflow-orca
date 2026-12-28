# Stage 2.7 live faults and contention

This record covers the partition and posting workloads in the [qualification plan](qualification.md).
It does not authorize a release. The base is `d33a3fdb355da6d2568e9fd4a7fc2f8fefca679f` plus the changes in this commit.
See the [source fingerprints](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/package-source-provenance.json)
and [shared fixture](../../../../tests/OrcaCore.ProviderCertification/DistributedResourceCertification.cs).
Release configuration, .NET SDK 10.0.403, six logical processors exposed to the runner.
The Docker images used were `postgres:17-alpine` (image ID
`sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4`) and
`mcr.microsoft.com/mssql/server:2022-latest` (image ID
`sha256:e07b9699a2b749969f19d86563ceeea22bd3a69f7f1db85a8d1ac4bdaf0c6f56`).

## A partitioned worker can still write

Each worker uses its own service provider. Close the first worker's TCP route to the
execution store while leaving its business connection reachable. Wait for real loss of
renewal, cancellation and expiry. Drive the same instance on another worker and repeat
twice. No clock advances or state rewrites force recovery. The fourth worker keeps its
connection. Restore workers 3, 2 and 1 in that order and replay late renewals,
observations and returns. A separate posting has to park until the fourth worker returns.

This is a controlled network break in a single test process. The workers are deliberately
kept alive and ignore cancellation. Business tables use independent connections to the
same database server. The outage affects only a selected route.
[Stage 2.6](stage-26-host.md) exercises process exits separately.

For **one valid slot**, both providers reached **four simultaneous bodies**. The
original posting was submitted four times. One write took effect and the unique
business key blocked three duplicates. The successor completed, giving two correct
receipts, five charged authorizations and zero remaining waits. Each break produced
one activity uncertainty, one owner renewal uncertainty and one possible overlap.
No former worker regained ownership, published the terminal result or freed the live
replacement's slot. An ordinary limit cannot guarantee a physical connection ceiling
across an outage. Use downstream idempotency or fencing when duplicate effects matter.

## Healthy contention

Three hosted workers start four waves of 16 postings against eight accounts. Hold
the transaction for 600 ms every fifth input and 180 ms otherwise. Roll back every
ninth zero-based input once after updating its account. Limit concurrency to four.
A high start allowance (1,000 per hour) retains the complete charge history without
rate throttling. Reconcile every account, receipt amount and ID, all three workers,
returned bodies, terminal workflows, authoritative waits and the derived wait table.

| Run | Time | Receipts | Rollbacks | Entries | Charges | Withdrawn | Peak | Duplicate submissions | Waits at end |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 9.94 s | 64 | 8 | 72 | 72 | 0 | 4 | 0 | 0 |
| SQL Server | 56.08 s | 64 | 8 | 72 | 72 | 0 | 4 | 0 | 0 |
| SQL Server separate repeat | 53.22 s | 64 | 8 | 72 | 75 | 3 | 4 | 0 | 0 |

SQL Server reported six expired visits, three stale observations and one uncertain
owner renewal in the suite. The standalone repeat reported four expired visits,
four stale observations and three unentered authorizations. The renewal uncertainty
did not recur during that repeat. The [renewal investigation](owner-renewal-follow-up.md)
later reproduced a disposal race and records a separate entry-count failure. Neither run showed excess entries, incorrect
balances or stranded waits. The timings and variation in charges warrant investigation
before setting production budgets.

Elapsed values are single observations from submission through reconciliation of
the four waves. They include concurrent test activity. They support no throughput
ranking or production latency claim.

Require exactly 72 confirmed entries and 64 distinct operations. Each extra charge
must have its own frozen, expired, unconfirmed dispatch, no fabricated return, a
replacement for the same operation and attempt, and a matching withdrawal metric.
A fresh dispatch always costs another start. The first version of this new test
equated charges with entries. SQL Server contention exposed why those counts can
differ. No existing protected assertion was relaxed.

The later [second-entry investigation](second-entry-investigation.md)
records a run with peak three and the resulting synchronization at the
start of the first wave. The timings above predate that fixture change.

## Failures retained and changes checked

* The first PostgreSQL receipt count compared a boxed 64-bit value to a 32-bit
  expectation. The shared test now projects bounded counts as integers on both
  providers. A later mixed run counted other tests' process-wide meter events.
  PostgreSQL now uses the non-parallel gauge collection. SQL Server already runs
  the resource cases in its shared collection.
* Under SQL Server load a queued append repeatedly discovered an obsolete set of
  active owners and exhausted the write deadline. Reserve the resource in normal
  lock order before discovering its owners. Read their reserved authority rows in
  canonical order using one command, preserving incarnation and identity checks.
  The extra JSON framing carries ordered GUIDs only.
* A busy budget then hit the five-second application-lock limit. Only a timeout on
  that ordinary reservation before writes returns a retryable conflict after
  rollback. A held-lock regression checks the absence of a grant and retries the
  same append. No ambiguous commit is retried through this path.
* SqlClient can report cancellation of the activity observation as a database
  exception after a body completes. The deterministic monitor test first failed
  on that path. Ignore this error only with the monitor token stopped. The live
  monitor fault still fails and the independent return write and publication
  fence remain mandatory.
* SQL Server could spend the rest of a scheduler turn waiting to authorize a step.
  An expired local visit now parks with an immediate due time before any grant.
  This stopwatch can only veto admission. The store still owns all durable times.
  When a turn expires after authorization but before entry, only the exact current
  owner can withdraw its unconfirmed dispatch. Preserve the debit, wake waiters
  and reject stale, duplicate and post-withdrawal attempts.

## Reproduction and remaining gates

Use Docker and run the following from the repository root. The two new tests log
worker, dispatch, schema, timing and ledger data to the TRX file. The partition
and contention cases have four- and six-minute cancellation budgets respectively.

```powershell
foreach ($provider in 'PostgreSql', 'SqlServer') {
    dotnet test "tests/OrcaCore.Providers.$provider.Tests" -c Release --logger trx --filter 'FullyQualifiedName~DistributedBank|FullyQualifiedName~AtomicOrdinaryDispatch'
}
dotnet test tests/OrcaCore.Integration.Tests -c Release --logger trx --filter 'FullyQualifiedName~ProtectedTransactionTests|FullyQualifiedName~Issue126'
```

The targeted runs passed 45 PostgreSQL cases, 49 SQL Server cases, 28 integration
cases (25 protected and three #126 controls), and 16 in-memory authority, confirmation
and drain cases. The provider runs included owner process tests, atomic dispatch,
storage reservations and resource confirmation. The PostgreSQL run also included
the oversized-envelope cancellation and restart test. The protected controls ran
before the final SQL lock change and shared authority reader extraction. The final
provider runs exercised the extracted reader.

The solution built without warnings. Core passed 458 tests, Durable passed 424,
and the infrastructure run passed 330. A separate check against the rebuilt
12-package feed passed the 14 API baseline cases. These are overlapping selections.
The resource verification script checked input digests. No new model proof is claimed.

The protected PostgreSQL controls include the unattended bank, verified stop,
retry disposition and the mandatory #77 missing-proof case. Missing evidence
continues to hold both tickets. The ordinary SQL Server workload does not certify
a protected SQL Server integration. The historical predecessor failure remains
recorded in the qualification plan.

Keep 7.1–7.3 open for the complete control and failure matrix, including the
unpaced #76 case with unrelated work, additional crash and ambiguous-commit
boundaries, matched workload repetitions, endurance and independent release review.
