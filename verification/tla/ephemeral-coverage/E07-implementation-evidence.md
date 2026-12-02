# E07 — start, retention and settlement seams

Date: 2026-11-27. Status: complete; independently approved by Astra 6.2.

Tested checkpoint `ec8f15754c0006d21b6df2536a1e978062bb5cce`, tree `37d123a7a6a4b320369147b1283034ca5ccb9fe1`, includes master `2e1afcc2f70e71e6554074a785984c8ccb64b121`, unchanged at entry and repeated qualification fetches. The [design](E07-start-retention-test-design.md) and [Astra approval](E07-astra-design-review.md) were committed before implementation at `7ac5dad9`. No production repair or public API change was needed. The existing 80 focused rows are reused; one new Fact adds one integrated row.

## Results

| Check | Executed result |
|---|---|
| Entry focused source baseline | 80/80 passed, zero skipped |
| Focused current source schedules | 81/81 passed, including the new two-cycle generation row |
| Complete ephemeral suite | 691/691 passed, all 690 inherited display names preserved plus one new |
| Complete core suite | 408/408 passed |
| Selected inventory/corpus/API/shutdown guards | 47/47 passed |
| New eligibility model | Three complete normal searches; 7,216,399 generated /1,914,240 distinct states total, zero queued; ten ordered witnesses and eleven targeted mutations satisfy their expected criteria |
| Existing start/idempotency models | All eight start and ten retirement profiles meet expected criteria; original bounds unchanged |
| Actual collateral ledger cleanup mutation | New row fails replacement ledger0 vs1, six adjacent rows pass |
| Actual collateral key-binding cleanup mutation | New row fails captured replacement replay, six adjacent rows pass |
| Restored mutation checkout | Seven passing rows; exact source bytes restored and clean detached worktree removed |

The [manifest](E07-evidence.json) records every runtime display name, profile command/result, state count, exact mutation source/message and retained entry hash. The [portable archive](evidence/2026-11-27-E07.zip) contains 239 entries /825,694 bytes, SHA-256 `6d2027e1ecd4cc5d893568b1bfb77984b3d9060078d05e46cb75f55b53ca10fe`. Every entry was reopened and hash/length checked. All final model records name the tested revision and empty tracked diff. Qualification ran locally on Windows x64 with SDK10.0.403 and the existing checksum-pinned Temurin21.0.9+10/TLCv1.7.4 runner. Hosted CI is not claimed.

## Coverage decision and new integration

Existing compiled cases already cover provisional ownership takeover after abort, independent keys, replay/conflict, age and count selection across definitions, delayed sample vs commit order, timestamp wrap/rounding, physical-unsettled and pin protection, cleanup outside the gate, retained handles and passive receipts. Their actual assertions are credited rather than duplicated. E03 retains host admission/shutdown and physical provisional ownership; E01/E02 retain late body and capacity ownership. The new model isolates eligibility and cleanup, and composes with the existing start and exact-generation retirement models.

The new partial RetentionInterleavingTests fixture creates three actual public authored instances under one key and performs two retire/reuse cycles. Each workflow waits for the same inbound fingerprint and then owns a one-second Delay. Runtime cleanup barriers are registered before facade acceptance. At11.5 and22.5 seconds, a real compatible replay's pin release selects retirement outside the last sweep. Its cleanup is held before facade removal. A direct route to that selected old instance reports typed InstanceNotFound with its old ID while its facade entry and accepted ledger still exist. The replacement is then accepted with a new ID, consumes the same event under its own ledger and owns a fresh physical service clock handle.

While old cleanup is held, both ledgers contain one entry and replacement redelivery is Duplicate for the new target. The old passive receipt is complete while the replacement remains unresolved. After releasing cleanup, old registry/runtime/ledger are gone, the replacement ledger remains one, its captured binding replays, and its exact clock wrapper/deadline/arm/fire/disposal observation is unchanged. The clock stays fixed across this cut. Advancing through the next sweep and exact due instant produces one fire and one disposal, then the replacement's own receipt settles. The same assertions repeat for the next generation; the final replay binds generation3, with three distinct IDs and physical service handles.

The clock wrapper records actual TimeProvider service timers; it does not claim an unexposed RuntimeTimerRecord ID or ScheduledTimer token. The test awaits the public receipt, then captured lifetime WhenSettled and dispatcher idle before advancing time. This respects receipt publication before retention Changed finishes. Both cleanup gates open first in finally, every replay/clock worker is observed, and real host shutdown must complete before fixture disposal. Internal live routing earns integration credit only; public authoring/handles retain their proper credit.

## Formal correspondence and challenged oracles

The [fragment/crosswalk](../ephemeral-retention/README.md) bounds two already accepted IDs to one physical owner, one pin cycle and one sample each. Age and Combined use clock0..3 and threshold2; Count factors out irrelevant time. Receipt readiness is atomic with terminal/last-owner return and independent of pins. Sample capture and stamp commit are separate; original timestamp and commit ordinal survive pin release. Manual retirement can win before a stamp. Age-first/count-second enforcement is one gate action; cleanup is external and separate.

The independent contract derives expected ID masks from physical/pin facts and historical ordinals, and compares them with actual retired and pending-cleanup sets. Every retired ID belongs to exactly one pending/cleaned partition, and cleanup occurs once. Per-ID sampling, stamping and cleanup enabledness are checked; no eventual external return or cleanup is assumed. Ordered observers demonstrate due-peer retirement while a physical owner or pin protects its unit; actual enforcement skipping the expired pinned unit before its final unpin retires it at the original sample/ordinal; manual selection while its peer is not physically ready, then peer stamp and count survival while old cleanup stays held; receipt publication while already pinned; ready receipt during and after held cleanup; reverse sample/commit order; and the younger ordinal expiring before an older fresh sample under Combined.

Eleven mutations challenge enforcement's physical/pin protection (manual eligibility remains intact), newest-victim count, refreshed ordinal, pin/cleanup-dependent or forgotten receipts, repeated physical cleanup, count-before-age, and actual dropped retirement/cleanup effects. The first large draft saved a whole old state and checked a reported victim set; it was aborted without proof credit and replaced with compact real-effect checks. No reduced runtime bounds or fairness assumption was used to hide that issue. The final searches complete at the reviewed bounds: Age937,376, Count11,280 and Combined965,584 distinct states. Existing start safety/settlement each have7,610 states and retirement safety1,472; the existing serialized positive control, six mutations and eight witnesses retain their actual separate outcomes.

## Scope and handoff

Eligible retention count excludes pinned and physically unsettled units; it is not a bound on all instances or memory. The new fragment assumes a fresh enforcement sample. Existing C# tests retain stale enforcement samples, timestamp ring arithmetic, delayed reads, indexing details and repeated sample interactions. It does not prove unbounded generations, unbounded C# refinement, performance, effect-safe retry or post-retirement deduplication. Cleanup failure/shutdown accounting remains the E03 and current source-test scope. Package source and public API inputs are unchanged from E06; no fresh package-feed or native qualification is claimed here.

Inventory is439 physical files /1,829 declarations and283 active files /1,141 declarations. The866 retired dispositions are unchanged. Continue automatically with E08 CI wiring and final area coverage review; retain historical wait-pilot qualifications as historical, draft the durable next-area entry plan, and do not implement durable work.
