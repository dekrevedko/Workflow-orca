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

The fan-out test allows 120 seconds overall. During the join it samples committed
progress once per second and fails after 22 seconds without a new posting receipt,
branch return or parent merge. A retry, a lease renewal or another read of the
same state cannot extend that interval. Failure diagnostics include the last
observed counts, checkpoint, reservations, outstanding leases and attempts.
The test still requires all twelve receipts and branch returns, the merge,
a result of twelve, the expected balance and no remaining reservations.

The additional management-read interleaving scenario delays a genuine projection SELECT result while another worker commits the only version-2 payment match. The public snapshot must describe one consistent committed state.

## Protected bank recovery

Run the [unattended example](../../samples/OrcaCore.Examples/PostgreSql/README.md#run-protected-bank-postings) or run the mandatory PostgreSQL regressions from the repository root. Docker is required.

~~~powershell
dotnet test tests/OrcaCore.Integration.Tests -c Release --filter "FullyQualifiedName~ProtectedTransactionTests"
~~~

The three-worker sample and the separate attested ledger control each reconcile 64 postings without operator intervention. Both register a trusted rollback reader on every worker. The verified-stop control exercises the same load without a reader. For each quarantined token it checks that all token-bound work has ended before confirming the stop. Production integrations must verify every effect channel against an authoritative source.

The [two-host negative regression](../../tests/OrcaCore.Integration.Tests/RealWorld/ProtectedTransactionTests.Quarantine.cs) pauses the first SQL transaction to capture both tickets. Without proof of rollback the retry can succeed while both tickets remain quarantined. Verify the queued successor cannot enter. Only after independent settlement can a peer submit an exact stop confirmation. Repeating that confirmation is idempotent. The test verifies both receipts, balances and complete drain.

The old opt-in [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) workload expected unassisted progress with neither evidence nor confirmations. On `e827b4d9` it stalled at 24 receipts with four quarantines and eight queued per pool. Previously it stalled after 34 commits with 14 waiting. The old environment flag is retired. The bounded control asserts the missing-proof behavior directly and requires successful recovery. No runtime release rule changed.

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
dotnet test tests/OrcaCore.Integration.Tests/OrcaCore.Integration.Tests.csproj --filter "FullyQualifiedName~ResourceLeaseRecoveryTests|FullyQualifiedName~ProtectedTransactionTests|FullyQualifiedName~SnapshotInterleavingTests"
```

Tests tagged `KnownIssue` retain their expected-behavior assertions and remain discoverable by issue number. Combine the class filter with `KnownIssue!=77&KnownIssue!=127&KnownIssue!=128&KnownIssue!=129&KnownIssue!=133` to focus on untagged cases.
