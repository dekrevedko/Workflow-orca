# Owner renewal during SQL Server disposal

This follows up on the [Stage 2.7 contention run](stage-27-live.md).
The original run retained counters only. A replay on `14827d20` captured a
specific cause of the same warning. The original exception cannot be recovered
from an aggregate counter.

## What happened

An instrumented build recorded only owner state, times and errors around
`DurableInstanceOwner.RenewAsync`. During a normal 64-posting run, worker epoch
3 began renewal at revision 1. About 81 ms later the owner's stop token was
canceled. SQL Server reported error 3980 (batch aborted) in the authority row
lock, before the renewal callback ran. The run emitted one
`owner_renewal_uncertain`, completed all 64 postings with eight expected
rollbacks, and recorded 72 entries and 75 charges. Three authorizations retired
before entry. The next epoch started less than a second later.

The [SQL Server regression](../../../../tests/OrcaCore.Providers.SqlServer.Tests/SqlServerTimerSchedulerCertificationTests.cs)
holds the exact transaction lock after an ordinary dispatch returns. The test
waits until the SQL session sees the blocked renewal, then disposes the owner.
SqlClient reported a database exception acknowledging user cancellation in
the lock request. The original code counted an uncertain renewal even though
the provider had released the exact grant and persisted the return. Both the
SQL case and the deterministic no-commit case failed with one warning instead
of zero before the correction.

## Why the release decides the outcome

The previous code emitted the diagnostic before checking cancellation.
[The owner](../../../../src/OrcaCore.Engine.Durable/Execution/DurableInstanceOwner.cs)
now defers this one decision for a database exception during ordinary owner
disposal. It awaits the existing independent release. The store requires the
same current grant including the revision. A committed renewal increments the
revision, so releasing the earlier grant cannot clear the new one.

| Observed result | Outcome |
|---|---|
| Interrupted command and confirmed exact release | Suppress the resolved warning |
| Committed renewal, lost reply, old release rejected | Keep the warning and preserve the newer grant |
| Interrupted command and release throws | Record uncertainty and propagate the release error |
| Failure during active renewal | Retire the owner and request cancellation as before |

This change adds no database call, network discovery, schema field or heartbeat.
It does not change grant expiry, charged starts, dispatch acceptance or protected
settlement. It does not discard SQL failures by message or error number.

## Verification

Run with Docker and .NET 10. Use separate test processes for each project.

```powershell
dotnet test tests/OrcaCore.ProviderCertification -c Release --filter 'FullyQualifiedName~InterruptedRenewalRequiresConfirmedRelease'
dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release --filter 'FullyQualifiedName~DisposingOwnerDuringBlockedRenewal|FullyQualifiedName~DistributedBank|FullyQualifiedName~BlockedOwnerRenewal|FullyQualifiedName~AtomicOrdinaryDispatch|FullyQualifiedName~DeadlockVictimReloads'
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests -c Release --filter 'FullyQualifiedName~DistributedBank|FullyQualifiedName~BlockedOwnerRenewal|FullyQualifiedName~AtomicOrdinaryDispatch'
```

The corrected build passed both [controlled revision cases](../../../../tests/OrcaCore.ProviderCertification/InstanceOwnerTests.cs),
six SQL Server cases and four PostgreSQL cases. Each provider reported three
owner renewal warnings for three real partitions. Neither healthy bank run
reported a renewal warning. Both reconciled 64 postings, eight rollbacks,
72 entries, 72 charges, peak four and zero remaining waits. The three
PostgreSQL protected controls passed separately, including #77 missing proof,
verified stop and unattended recovery. A separate SQL Server rerun with
the added mismatch diagnostics passed both the blocked-owner case and the
bank workload with 72 entries, 73 authorizations and one unentered withdrawal.

## Independent finding to retain before merge

In one of nine instrumented baseline bank runs, the first wave contained an
unexpected second confirmed entry for a posting expected to enter once.
The renewal trace had no renewal attempt in that run. It does not establish
a duplicate business effect or explain the additional confirmation. Seven
later instrumented runs passed. The original assertion remains in force.
[The contention test](../../../../tests/OrcaCore.ProviderCertification/DistributedResourceCertification.cs)
now records per-job invocation and dispatch identity, attempt, epoch, expiry
and return on mismatch. The [second-entry investigation](second-entry-investigation.md)
adds transaction outcomes and exception types, and shows how to distinguish
a retry from replay of the same attempt. The historical cause remains open.

## Integration handoff

Keep the confirmation-outcomes PR independent and integrate its merged base
before publication. PR #144 already uses AC-699 and AC-700 for Durable terminal
observation. Reconcile the Stage 2 identifiers and all dependent inventories
against the final combined ledger. The parallel proposal provisionally uses
AC-707 and AC-708. No renumbering is performed here. The parallel investigation
also reported that delaying the detached read across checkpoint versions 12
and 14 reproduced the protected confirmation failure on `819ba150` and passed
with the two source changes from `d0718e29`. Repeat that regression on the
combined tree.
