# Isolating a blocked admission

[Task 4.6](../tasks.md) covers the lock order and the ability to progress on
other keys. The wider process failure matrix remains under tasks 4.2 and 7.2.

## Transactions

[SQL Server](../../../../src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowRecords.Routing.cs)
discovers routing dependencies, reserves the recipient and resource in the
ordered prefix, reads the active owners, then reserves those aggregates and
the remaining work keys. It rechecks the witnesses before mutation.
[PostgreSQL](../../../../src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs)
reserves a cold budget using unique insertion, locks that row for update
and locks the necessary authorities in order. Both use the
[shared election](../../../../src/OrcaCore.Provider.Abstractions/RelationalInstanceAuthority.Ordinary.cs).
The authority and reservation sequence protects the decision, activity,
head and receipt. A return updates authority and wake state. A later election
inspects the previous owner's state before reclaiming a slot. The return
path does not take a budget lock under the owner lock. A host-local visit
has no shared budget witness set.

## Two phases in a real database

[The common scenario](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.Resources.cs)
registers a job using `orders-db` and pauses its append on a fresh store,
then repeats after the first commit. A separate worker uses `orders-DB`
in the same partition. During each pause that worker must register a real
definition, commit a workflow, park two more on its one-start window,
cancel one and discover and complete the other at the window boundary.
The paused body must remain outside author code until release. Both rounds
end with exactly six entries, two distinct budget rows and zero wait rows.

- [PostgreSQL](../../../../tests/OrcaCore.Providers.PostgreSql.Tests/PostgreSqlTimerSchedulerCertificationTests.cs)
  uses the existing pre-commit hook in a dedicated database. It selects
  the transaction that has taken the budget table's write lock.
- [SQL Server](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerTimerSchedulerCertificationTests.cs)
  observes the schema-specific budget command before execution, after the
  reservation set has been taken. A trigger waiting inside the statement
  exhausted the provider's five-second command timeout on the initial trial.
  The command-completed notification also allowed the body to race ahead.
  Neither trial earned credit. The final test leaves the timeout unchanged.

The provider tests use a controlled authority clock on the second worker.
This exercises discovery without waiting for a real minute. The barrier
bounds an interleaving. It supplies no latency or throughput measurement.

## Regression results

Both provider projects passed the two admission tests and the following
related controls. The SQL Server restore test includes interruption before
and after commit and checks the accepted plan after a lost reply. Conversion
from the predecessor starts with empty ordinary budgets. These tests do
not certify an in-place downgrade of a live ordinary catalog.

| Filter group | PostgreSQL | SQL Server |
| --- | ---: | ---: |
| BlockedBudgetAllowsIndependentCatalogAppendCancellationAndRecovery and AtomicOrdinaryDispatch | 2 | 2 |
| StorageReservationTests, SqlServerAdmissionTests, PopulatedRestore_RetriesEachBoundary_AndInspectsLostCommitReply and SourceProofDamage_BlocksTheTargetAcrossRetry | 8 | 20 |
| BlockedOwnerRenewalTimesOutAndCannotReviveAfterTakeover, DisposingOwnerDuringBlockedRenewalReleasesCleanly and DeadlockVictimReloadsTheCommittedEpochBeforeRetry | 1 | 3 |

Use `dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release`
or the SQL Server project with `--filter FullyQualifiedName~<name>`
for an individual control. The third row counts only the cases declared
by that provider. The SQL Server provider remains experimental.
