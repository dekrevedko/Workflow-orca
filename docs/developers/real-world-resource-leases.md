# Real-world resource leases and protected transactions

This development pass extends [the durable recovery catalogue](real-world-recovery.md) with real PostgreSQL transactions protected by atomic resource leases, exact operator reconciliation, and multi-worker contention. Each resource or protected-transaction test owns a disposable PostgreSQL 17 database.

The workload consists of synthetic warehouse orders and bank postings. A posting writes an operation-based receipt and updates an account inside a SQL transaction. Real PostgreSQL statement errors cause rollback, acknowledgement loss happens after commit, and selected transactions hold row locks for up to 2.1 seconds. The recovery test verifies physical SQL settlement before confirming quarantined tokens.

## Resource governance plan

| Scenario | Acceptance condition |
|---|---|
| Atomic two-pool head-of-line admission | No partial reservation or younger demand bypassing the blocked head. |
| Remote queued cancellation | Cancelling the head removes its queue eligibility before the next order is promoted. |
| Resize debt and worker replacement | A three-unit reservation survives shrink to one, with its original ticket and historical response. |
| Resize-driven admission | Increasing capacity wakes an otherwise impossible atomic demand. |
| Mixed review deadlines | Only the due ticket is marked, the obligation reports ReviewMarked, and capacity stays reserved. |
| Sequential scopes | Distinct protection and operation identities, with capacity restored before later work. |
| Concurrent resize replay | 24 callers obtain the same original response, and conflicts leave the other pool untouched. |
| Queued workflow deadline | An expired demand reserves no capacity and cannot revive after resizing. |
| Wait-only lease timeout | No protected step entered, so the next queued order can acquire both pools. |
| Loop scope re-entry | Four visits of one authored location receive distinct identities and survive replacement. |
| Dynamic permit wait | The exact two-pool ticket group persists across replacement and resumes through a dynamic wait. |
| Independent parallel work | A blocked lease branch does not suppress unprotected sibling progress. |
| Parallel local timeout | Only the timed-out resource owner releases its capacity while the independently held sibling settles. |
| Governance history | 130 committed resize operations cross storage anchor boundaries and replay their exact historical responses after replacement. |

## Protected settlement plan

| Scenario | Acceptance condition |
|---|---|
| Lost commit acknowledgement | A replacement reconciles the original receipt, logical operation, and lease token. |
| Step timeout and retry | SQL rolls back, retry retains protection, and exit quarantines until confirmed. |
| Definite rejection | A pre-effect business rejection releases both pools before the next invoice. |
| 64 protected postings | Three workers process waves of 16 concurrent submissions with rollback faults and long row locks. Every account and receipt must reconcile. |
| Bounded fan-out | Twelve postings share two atomic pool reservations and settle to a complete join. |
| Offline authorization | A held authorization lease survives replacement and the posting finishes with its original token. |
| Blocked release and definite failure | Terminal failure cannot become visible before the governance release append succeeds. |
| Two quarantined transactions | Only physically rolled-back token-bound work can be confirmed. Conflicting confirmation IDs elect one winner. |
| Blocked release and normal parent | The next receipt step cannot enter until the release commits. |
| Disconnected start caller | An accepted posting can be reopened and completed using its original identity. |
| Quarantine reconciliation at load | 24 authorizations across three workers drain after trusted SQL settlement and exact stop confirmations. Balances, receipts, and both pools reconcile. |

The additional management-read interleaving scenario delays a genuine projection SELECT result while another worker commits the only version-2 payment match. The public snapshot must describe one consistent committed state.

## Verified recovery and the open quarantine regression

The default 64-posting test drains four waves across three workers. It confirms a quarantined token only after the ledger has observed its work finish and all its SQL transactions and connections have closed. The test checks all receipts, account balances, operation identities and both pools.

The same workload without confirmations reproduced [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) on the integrated branch. Four quarantined reservations left 14 orders waiting after 34 commits. Run that stricter check separately to test whether workers can drain every wave without intervention.

~~~powershell
$env:ORCACORE_RUN_KNOWN_GAPS = "1"
try {
    dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~LongProtectedTransactionsUnderThreeWorkerLoad"
} finally {
    Remove-Item Env:ORCACORE_RUN_KNOWN_GAPS
}
~~~

## Historical observations

| Issue | Regression | Evidence |
|---|---|---|
| [#127](https://github.com/dekrevedko/Workflow-orca/issues/127) | MixedPoolReviewDeadlinesMarkOnlyDueTicketsAndDoNotReclaimCapacity | A marked ticket was exposed under an obligation still reporting Held. |
| [#128](https://github.com/dekrevedko/Workflow-orca/issues/128) | DefinitePreEffectFailureCannotBecomeTerminalWhileLeaseReleaseCommitIsBlocked | A pre-effect rejection became Failed while the database lock prevented the ticket release from committing. |
| [#129](https://github.com/dekrevedko/Workflow-orca/issues/129) | SnapshotPausedAcrossPaymentMatchCannotInventVersionOrLoseAuthoredDeadline | A paused management read returned Waiting with zero authored waits when the only payment matched concurrently. |

The protected fan-out and 64-posting cases independently reproduced [#77](https://github.com/dekrevedko/Workflow-orca/issues/77). The former committed four to six of twelve postings and then had both pool slots quarantined. The latter committed seven to eight of the first sixteen postings, quarantined all four slots, and left the remaining orders waiting. No crash was introduced. The offline posting scenario also retained a quarantined reservation after successful output. These are related observations for the existing healthy-worker quarantine investigation.

The complementary recovery case successfully drained 24 postings through verified token-targeted stop confirmations. The workloads exercise bounded development contention, with independent worker hosts running inside one operating-system process. The failing cases retain their original contract assertions.

The complete second-pass run executed 26 cases, with 17 passing and nine failing. Seven failing cases reproduced the tracked issues above. Two additional cases involving sequential lease scopes and queued-deadline cleanup failed intermittently in that run, then both passed in a focused recheck with additional diagnostics. A six-run follow-up classified the first as #77 and confirmed a new queued-deadline cleanup defect, #133. See the [recovery follow-up](real-world-recovery-followup.md) for the deterministic regression and full repeat results.

## Running

```powershell
dotnet test tests/OrcaCore.Integration.Tests/OrcaCore.Integration.Tests.csproj --filter "FullyQualifiedName~ResourceLeaseRecoveryExamples|FullyQualifiedName~ProtectedTransactionExamples|FullyQualifiedName~SnapshotInterleavingExamples"
```

Tests tagged `KnownIssue` retain their expected-behavior assertions and remain discoverable by issue number. Combine the class filter with `KnownIssue!=77&KnownIssue!=127&KnownIssue!=128&KnownIssue!=129&KnownIssue!=133` to focus on untagged cases.
