# E06 — continuation ownership, resumed identity and timer dispatch

Date: 2026-11-27. Status: complete; independently approved by Astra 6.2.

Tested checkpoint `a8ae303d9fac86446a4fb551f8965b1ca39dc478`, tree `607520c782480388ba29f5525624cd5c812b12aa`, includes master `2e1afcc2f70e71e6554074a785984c8ccb64b121`. Entry and repeated implementation/review fetches retain that master. Design/amendment approval preceded implementation at `efc2694c`; three independently reviewed supplements cover committed cancellation, the host gate before linked-token signalling, and scoped timeout outcomes. The [candidate review](E06-astra-candidate-review.md) approves the model/API/package/OpenSpec candidates. Later test-only checkpoints align the exact core contract, AC traits and physical timer-disposal oracle; production and model semantics are unchanged between `01a53dfb` and the tested checkpoint.

## Executed evidence

| Check | Result |
|---|---|
| Entry focused baseline | 39/39 passed |
| Complete ephemeral suite | 690/690 passed; nine new declarations / 31 new rows |
| Complete core suite | 408/408 passed |
| Selected corpus/inventory/shutdown/API/package guards | 47/47 passed |
| New continuation model | Nine normal searches complete; 260 generated / 166 distinct total, zero queued; 15 reachable witnesses and 18 independent-property mutations exactly as configured |
| Current wait-pilot focused/control profiles | 28 expected outcomes, including both handover safety/progress searches |
| Runner self-classification controls | Six expected classifications, including rejection of unrelated violations, parser errors and timeout-as-proof |
| Actual production repair-removal controls | 15 restored mutations x31 rows = 465 executions; 31 intended assertion failures and 434 adjacent passes; restored 31/31 |
| Exact package/source/API qualification | All 12 package DLLs equal their current frozen Release assembly; 11 API baselines unchanged, one nullable get-only property added |
| Strict OpenSpec validation | Passed for repair-ephemeral-continuation-commit-boundaries |

The [machine manifest](E06-evidence.json) records actual display names, per-profile commands/results, historical input hashes, package assembly/source identities, exact mutation messages and every retained file digest. The [portable archive](evidence/2026-11-27-E06.zip) contains 727 entries / 3,043,378 bytes, SHA-256 `ac36fc50ae101055a4ae7b895275730333646f4a0edffc8e7154fc6f3d35634c`. Every ZIP entry was reopened and checked against its length/hash. Final TLC runs record the tested revision and empty tracked diff. SDK10.0.403, Temurin21.0.9+10 and checksum-pinned TLCv1.7.4 were used locally on Windows x64; hosted CI is not claimed.

## Runtime changes and assertions

The shared EventEnvelope now exposes nullable get-only CausationEventId. The retained five-argument internal constructor delegates with null; the additional six-argument internal constructor and ephemeral conversion preserve inbound cause. Exact reflection/nullable metadata guards and all twelve assembly baselines qualify the additive surface. The internal per-target router fingerprint uses framed null/length/UTF-16 code units, UTC ticks and payload bytes, preserving isolated surrogate distinctions. T01 crosses dynamic/structural, typed/payloadless and null/present cause, checks detached payload and all metadata, and proves first admitted consumption is one-use. T02 distinguishes exact repeated delivery from changed-cause conflict without consuming the next occurrence. Its delimiter sample is value coverage; general cross-field framing follows the reviewed source, not an isolated collision test.

Before irreversible progress, a failed Delay continuation cancels only registrations introduced by its discarded graph, using exact runtime-record references, then restores its trigger/graph. T03 proves no ghost reservation/wait, no old callback retargeting an earlier deadline, and preservation of an unrelated parked sibling's exact wait/deadline. Existing automatic timer retry and E04's equal-text block/resource authority controls remain passing.

Once a step is physically admitted, an event consumes its wait, a child terminal commits, or a merge commits, later faults cannot rewind that work. A lane-owned progress version fences the selected callback. Accepted ordinary structural faults publish failure against the current instruction/graph; propagated workflow/host cancellation marks the timer so the outer WorkflowInstance cannot restore it. T05 isolates step, pure child and empty merge progress, current authored failure locations and single execution after an extra manual tick. The actual host cut holds synchronous disposal of a real service timer while the stop worker has sealed callbacks but has not signalled the captured instance token; stopping cancellation remains authoritative. Observers inspect unresolved runtime work before the queued terminal command can clear it. All gates/commands drain in finally.

A committed timeout removes its exact event arm once, chooses the shape-specific reducer before changing authoritative state, and releases its reservation once even on exceptional unwind. T04 holds actual fault/cancel/terminate cuts before terminal cleanup; T07 checks ForEach indexed failure and pending-item refill at capacity one; T08 checks both shapes and both timeout/ordinary-failure resolution orders with exact ordered causes and failure locations. Root timeout and lower-level generic precommit retry controls remain passing.

The internal manual timer dispatcher uses caller cancellation for admission and observation; an accepted callback retains workflow/host cancellation without inheriting a local observer's token. Successful callback completion discharges its exact service timer before cancellable snapshot observation. On error, only remaining unprocessed claims are released. T06 uses two due timers at both cancellation cuts, exact fresh InstanceIds and body counts, and counts real service-owned clock handles:2 before admission,2/1 after pre/post cancellation,0 after fresh dispatch while both workflows still wait. This exposes a claimed-but-hidden leak before terminal cleanup can mask it. Observer hooks outside the guarded callback loop are not covered by an unconditional all-errors claim.

## Independent negative evidence and provenance

Repeated deterministic pre-repair reds, source/test snapshots and final restored controls are retained. The final controls remove cause conversion/fingerprinting, speculative wait/delay compensation, each step/merge/child fence, timeout commit marker, Delay outer marker, host-cancellation predicate, ForEach timeout reducer, timeout-final aggregate, caller-token separation, physical completion and completion-before-observation ordering. Parser/build failures earn no credit. One exploratory outer-timeout catch deletion caused a duplicate-release exception during cleanup and masked the intended assertion; it is retained as a diagnostic only. The precise missing-marker control produces the intended old-arm assertion. An exploratory missing-Complete control originally passed31/31; that exposed and led to the independently approved physical disposal oracle, after which both rows fail correctly. Those exploratory results are separated from the final fifteen credited controls.

The new canonical capability has four exact synchronized requirements. The live provenance record is247 rows /66,201 bytes, SHA-256 `9647860cda14442e4122b4203caa159315569272d80a1e79ff7e65ddb9810a82`; removing only the four additions recovers the prior243-row record byte for byte. All fifteen predecessor canonical content rows, numbered-document predecessor reconstruction and superseded human evidence hashes remain pinned. Actual eight-stage progress is separate from the immutable amendment proposal. Exact task text, schema, design hash and phase/final-review linkage are guarded. Inventory is438 physical files /1,828 declarations,282 active files /1,140 declarations;866 retired declarations retain their dispositions.

## Proof scope and remaining area work

[The new fragment/crosswalk](../ephemeral-continuation/README.md) uses two registration generations, one captured callback, one unrelated retained sibling, one selected irreversible site and two batch timers. Separate predicates derive legal firing time, cleanup ownership, release count and fresh snapshot membership from observations rather than mutation flags. No fairness/external-return or unbounded C# refinement claim is added. Scoped timeout policy/order is qualified by the real runtime rows and composes with E05.

The historical wait-pilot full-bound target proof remains at `66f0bc15` and is not relabelled a current run. Current modules/configs/profile manifest/tool pins and dedicated target runner match that qualification by retained hashes; common runner differences are source-capture additions. The fresh28 controls and six runner checks support current correspondence. The six original joint searches remain inconclusive, with the reviewed two-observer projection argument unchanged.

No durable code changed. Its retained five-argument friend call still supplies null; durable pending-resume causation/timestamp qualification is explicitly carried to the next-area plan. No native or hosted acceptance is inferred. Next: E07 start/retention/settlement seams, then E08 CI and area closeout, with Astra review and master checks before each.
