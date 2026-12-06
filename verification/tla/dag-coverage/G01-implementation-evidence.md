# G01 — reconciliation authority

Status: implementation, focused controls and full ordinary Hosting regression
pass; final receipt review pending. Source base is planning commit `d0288afb` on
master `b505c64f`; runtime/test changes are identified by the case receipt.

## Reproduced failures and repair

In-memory and both real SQL providers reproduce the same failure: A's saved join
contains output 42; controlled valid-schema checkpoint corruption changes A's
output to 43; actual join redelivery poisons the notice and faults the DAG.
Reconciliation nevertheless returns `Committed`, clearing the fault. All three
red rows fail at that intended outcome assertion, with no errors or skips.
The fixture creates contradictory evidence deliberately; no spontaneous database
corruption or supported operator repair mechanism is claimed.

The initial ranked hypotheses were terminal-only validation, unavailable output
definition, and stale parent version/turn. The red has an installed definition
and current version/turn. Replacing only the joined-node observation with the
authoritative terminal reader and existing saved-join validator removes that
failure. Missing terminal authority now returns `IntegrityConflict`; unjoined
children retain the existing observation path. The validator's output, failure,
state and legacy cancellation rules remain unchanged. No public API or contract
change and no new model are needed for this fact comparison.

A control with matching restored evidence and a stale same-run fence then
reproduced a second defect. Provider errors use the existing
`WorkflowConcurrencyException` / `WF-LEGACY-CONCURRENCY` with a `DAG_*:` message;
reconciliation previously compared only the outer code, throwing the expected
stale-fence rejection. The bounded repair extracts the leading token only for
that exact legacy type/code. Recognized tokens map to existing outcomes; unknown
protocol/storage failures still propagate. A live wrong-purpose turn tests real
`DAG_PROTOCOL_INVALID` propagation on all three providers. Other DAG callers'
similar translation remains a separately scoped candidate.

## Focused evidence

The final shared schedule passes with InMemory, PostgreSQL 17 and experimental
SQL Server 2022. It independently reads corrupt output 43, checks rejection and
unchanged checkpoint payload bytes/tail, restores original output 42 using the
latest checkpoint version, and verifies acceptance of the same unbound operation.
Replay returns the original winning version even after a later fault advances
the head. Reusing the original join's operation conflicts without another write.
Only one join and one reconciliation append exist. Three node ordinals and both
unadmitted siblings remain unchanged. This proves no new admission, not retention
of a separately occupied physical slot.

The actual second dispatch retains the notice ID, owning run and payload and
advances its attempt exactly once. Later reads verify retained poison state/code/
detail. The provider port does not expose post-poison payload/owner/attempt
columns; no separate byte-exact reread of those hidden columns is claimed.
Every no-work check selects all three child kinds, not only join notices.

Three production source mutations are killed by the named ordinary fixture:
skipping saved-join validation, trusting unavailable terminal authority, and
dropping native conflict translation. Each runs between two passing executions
of restored source: three expected failures and six positive flanks. Native
compiler failures do not count. The repaired production bytes are restored
exactly, SHA-256 `c8733aa82b100482e127297375a17ceb73bbfa64820fb672615976a645f3b60c`.
These mutations run in-memory; no SQL mutation coverage is claimed.

Raw red/green logs, ordinary TRX, native SQL XML, all mutation/flank outputs and
source identities are retained under `.codex-run/dag-coverage/G01/`. The first
attempt had a missing test-file using directive and is only a compiler failure.
`green-1` is the independently exposed stale-fence failure, not a passing result.
Historical and current evidence must remain attributed to their actual sources.

The full ordinary Hosting regression passes exactly 172 named rows, with all
sixteen TRX counters retained and zero extra/unexecuted/skipped rows. The strict
repository TRX validator accepts that name set. The maintained D07 inventory
adds this one ordinary row and separately excludes both explicit SQL rows; its
source list gains the one test file. Counts become 172 = 162 + 10, with 54
excluded explicit rows across 21 methods. The wrapper's reviewed inventory pin
and counts are updated, and the script parses. This is inventory maintenance
validated against actual native discovery/results; a full clean wrapper/hosted
run at the eventual final area head remains G07/G08 work. Master was fetched
again before evidence review and is still `b505c64f`.
