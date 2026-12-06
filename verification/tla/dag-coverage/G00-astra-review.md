# G00 inventory and G01 design review

Verdict: **approved for tests-first G01**, by two commissioned Astra 6.2 peers
on 2026-12-05. This is same-authoring-session technical review. It does not
preapprove a runtime repair, qualification of unexecuted cases, release or merge.

Reviewed base: `b505c64f38d830535d429dd4fb26f9ba490df6f0`.

| Reviewed draft | SHA-256 |
| --- | --- |
| `docs/implementation/tla-dag-verification-plan-2026-12-05.md` | `60cf1ce75c0524031e5a4f5c02a02380dcb9d8a2dd6d01d511618c5427914a18` |
| `G00-inventory.md` | `ceca02f6bda6047a3631b5e1700b9313d4f0e57894c1d75ec331b1f4fe917bd3` |
| `G01-design.md` | `6501e9b608eddf0e9f4ac5553761b07e879bf83ee21998f25aff4bfbd239cd8d` |

Both peers read reconciliation, terminal-child materialization and the existing
join validator. They confirmed 19+11 manifest profiles, the twelve explicit SQL
controller rows, the old durable test exclusion and the current Task 3.1 owner.
No new model is justified for a single authoritative terminal-fact comparison.

The existing three-node fixture proves no new admission; it does not hold an
occupied sibling slot. Output 42-to-43 also changes its recomputed fingerprint,
so no independent fingerprint-check claim is allowed. Preserve missing-definition
and legacy cancellation behavior. Compare independently loaded parent state and
unchanged poison/work. Rejected operations bind no ID; restoration may reuse that
ID. Accepted replay returns the original winning version before current
version/status validation. Check a stale same-run fence after restoring matching
facts so an earlier mismatch cannot mask it. No atomic cross-stream snapshot is
claimed under concurrent synthetic corruption.

Fresh baseline at the reviewed base: Hosting Release `-warnaserror`, filter
`FullyQualifiedName~Dag`, native exit 0. Raw TRX contains **92 Passed and 15
NotExecuted** rows (107 total); its counters report executed/passed 92 and zero
failures/errors/timeouts/aborts. The console says skipped 0, and the TRX
`notExecuted` counter also says 0 despite fifteen explicit rows. Execution credit
is therefore the actual 92 passing row identities, never the console summary.
Raw TRX SHA-256: `4db439da5403ba39f7f1c324154366f5f0df655be8eacac54a35bc94cc5ab7fd`.
Raw log, TRX and parsed identities remain under ignored
`.codex-run/dag-coverage/G00/`. Explicit recovery, native SQL and TLC have no fresh
execution credit from this ordinary baseline. Later case/area receipts must
retain their own raw evidence and actual source.
