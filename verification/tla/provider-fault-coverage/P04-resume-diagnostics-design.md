# P04 — durability and complete writer diagnostics

Resume source: `8b1e7968496752c6ade78e8ee7543c9eec8ee452`; current integrated
master: `3e86f3ea424501b562e29d61f5772031687b3b82`.
New reviews use Astra 6.3 under the owner's 2026-12-11 instruction.

The historical hosted run `48728269392` has two unqualified failures. The
PostgreSQL attempt-control before flank changed its committed frame. That row
did not print component differences or effective settings, so its exact loss
and cause remain unproved. A separate native development guard measured all
three durability settings off under the default builder; an explicit durable
profile subsequently preserved the frame. These distinct observations justify
a stronger fixture without retrospectively classifying the old row.

Replace the PostgreSQL builder command with `fsync=on`, `full_page_writes=on`
and `synchronous_commit=on`. Measure native settings before and after the crash,
and bind the actual candidate writer's trigger-log sample to its container,
application tag, PID, transaction, instance and timer. Require agreement with
the separately printed native samples. Challenge a different raw PID prefix,
post-restart boot and database as independent negative controls. Full frame
equality and all old P04 oracles remain mandatory.

The SQL native row reports an outward transaction-dispose NullReferenceException.
Eight earlier Linux diagnostic executions observed a real body SqlException
and an outward SqlException, with no disposal NRE. They do not reproduce or
resolve the hosted failure. Preserve this provenance and never accept an NRE
or substitute a passive command event for the outward append outcome.

The SQL fixture must preserve its original failure through every owned cleanup,
join the real writer task, and emit a labeled fallback observation if it failed
before the normal writer diagnostic. Record stage, tag, actual outward outcome,
joined/unjoined state, cancellation and every cleanup failure. Attempt disposal
of all owned I/O resources in reverse acquisition order; when the body succeeded,
cleanup failure must fail the test. Use the original exception instance and
stack. A deterministic regression exercises that same fixture lifetime with
primary-only, cleanup-only, dual faults, success and cancellation. This changes
test-controller diagnostics and cleanup, not provider exception semantics.

Cancel and join an unproved writer before releasing its live controller lock.
If joining fails, dispose the owned database before the controller and attempt a
bounded final join. Keep diagnostics and cancellation resources alive until that
join, then dispose that late tier. Emit one machine-readable final cleanup
receipt on every SQL path. Native positives and intended source-mutant reds
both require a joined writer, zero cleanup faults and completed disposal of all
registered resources. Missing, duplicate or dirty cleanup records are rejected.
Validate passing source-control flanks through the complete native checker,
including frame and identity oracles; counts alone are insufficient.

Qualification requires exact-source native positives on both providers, all four
native comparator removals with named failures and restored passing flanks,
artifact rejections/restored positives, the fixture-lifetime regression, and
fresh committed Linux qualification. Preserve earlier red evidence. P05 remains
pending until this coherent follow-up is reviewed, qualified and committed.
