# G01 — authoritative reconciliation of an existing join

Design target: entry `b505c64f`; Astra 6.2 approval required before implementation.

## Question and contract

Can `ReconcilePoisonAsync` return a run to progression while a joined node's
saved outcome disagrees with its authoritative terminal child fact? The canonical
runtime requires authoritative joins and reconciliation; the owning run contract
requires rebuilding retryable work from authoritative child facts while retaining
old poison diagnostics. Mere terminality cannot establish that the saved join is
valid. A fault must retain all uncertain admissions until authority agrees.

The source audit identifies a candidate, not a reproduced defect:
`DurableDagIntegrity` observes the child and skips a joined node whenever it is
terminal. `DurableDagChildCoordinator.ValidateJoined` separately validates saved
state, failure, output contract/fingerprint/bytes and cancellation origin. The
existing `JoinRace_ChangedTerminalOutputOnRedelivery_FaultsWithoutASecondJoin`
fixture stops at the integrity fault, before reconciliation.

## Deterministic runtime schedule

1. Use the real Hosting child pump, event/outbox stores, continuation driver and
   existing three-node branched fixture. A completes with output 42; a dependent
   and independent sibling have no child admission. This fixture proves absence
   of new admission, not conservation of an occupied sibling slot.
2. Claim and apply A's join without acknowledging it. Save the joined node,
   child identity, parent history/version, unadmitted siblings and original notice.
3. Through the existing controlled corruption seam, write a valid alternate
   checkpoint output 43 under the same schema. Redeliver the claimed join after
   expiry. Require the real poison disposition and `IntegrityFaulted` event.
4. Acquire an actual fresh reconciliation turn. Use a fresh operation ID and
   current expected version. While contradictory evidence remains, require
   `IntegrityConflict`, no parent append, no new work, no second join, unchanged
   nodes/admissions and unchanged poison ID/payload/owner/attempt/code/detail.
   Compare independently loaded parent checkpoint/head; no receipt is bound for
   the rejected operation. Test wrong-version
   and stale-fence controls where their distinct return is observable.
5. Restore the fixture's original child checkpoint payload using the *latest*
   workflow stream version. This is explicit synthetic evidence restoration,
   not a public repair API. Retry the same uncommitted operation with a live
   reconciliation turn: require one `PoisonReconciled` append, unchanged existing
   join and old poison, and only justified sibling work. Exact replay is
   `Existing`, appends nothing and does not create duplicate work. Reuse of an
   operation belonging to another record must conflict.

The 42-to-43 case also changes a recomputed fingerprint; do not claim it
independently distinguishes a bytes check from a fingerprint check. An unknown
definition can make the authoritative terminal reader unavailable; retain the
fault in that case. Keep alive/absent child observation on its existing path.

Exercise independently falsifiable contradictions in a small table if the same
real seam supports them: successful output bytes and contract/fingerprint, saved
failure/state, and contradictory cancellation origin. A parameter is justified
only if it reaches its intended authority check. Keep the clean reconciliation
fixture as a positive control. Source mutations that bypass each newly enforced
authority check must fail the new assertions between positive runs.

## Implementation constraints and evidence

Prefer sharing the existing join validation so replay and reconciliation cannot
develop different output/cause rules. Preserve legacy cancellation ambiguity:
an existing valid join retains its classification when old records cannot prove
origin; contradictory modern origin must fail. Do not broadly catch protocol or
storage exceptions as a successful reconciliation, rewrite old poison rows,
append a second join, or release admission merely because a child is terminal.

No new model is required to restate this single terminal-fact comparison. A model
may be added only if reproduction reveals a separate ordering question. Native
fixtures are the oracle here. A required gate is genuine provider execution for
any claimed PostgreSQL/SQL Server behavior; an in-memory test alone receives only
in-memory credit. Save raw failure, positive result names/counters, source bytes,
mutation/flank evidence and fresh source identity, then obtain Astra review before
the implementation commit. G07/G08 provide maintained exact-head hosted coverage.
