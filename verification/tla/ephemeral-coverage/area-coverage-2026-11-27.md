# Ephemeral verification area coverage

Status: E00–E08 complete; original qualification [approved by Astra 6.2](E08-astra-review.md)
and final master integration [independently approved](E08-master-sync-astra-review.md)
under the [differential design](E08-master-sync-test-design.md).
Branch: `codex/ephemeral-tla-coverage-plan`. E08's tested commit is
`5292f94bdec6bdec1fdf92b9f64f74a44c0c7001`, tree
`6f65bf9cb0a222ce561108d5b2c1bb85a97bba4b`. Master remains integrated at
`2e1afcc2f70e71e6554074a785984c8ccb64b121`, checked at entry, periodically,
before review and at final evidence packaging. Closeout documents project those
tested facts; they do not replace the frozen implementation identity.

Final master integration: tested two-parent merge `78746a89`, tree `11a92934`,
includes master `131cfbd0` (PR #49), unchanged at the review fetch. Fresh results
are 691 ephemeral, 408 core, 47 selected guards and all 324 Infrastructure guards
(the 47 are included), five in-memory schedules and twelve exact fresh package
assemblies. All 37 strict OpenSpec items, 42 validators, five routing negatives
over 1,044 owning paths and 44 historical comparisons pass. All 721 semantic
inputs match the original E08 cut and all 117 provider/certification inputs match
master. Current inventory is 441 physical files /1,838 declarations and 285 active
files /1,150 declarations; 866 retired dispositions remain unchanged. The original
model results retain their actual revisions. See the [integration report](E08-master-sync-implementation-evidence.md)
and [machine evidence](E08-master-sync-evidence.json), with 893 verified archive
entries and the [final integration approval](E08-master-sync-astra-review.md). No hosted or fresh database run is
claimed.

| Case | Qualified question | Case record |
|---|---|---|
| E00 | Actual compiled coverage and excluded declarations | [Inventory](E00-coverage-inventory.md), [baseline](E00-baseline.json) and [Astra inventory review](../../../docs/review/tla-ephemeral-e00-astra-review-2026-11-27.md) |
| E01 | Logical attempt election versus physical return | [Evidence](E01-implementation-evidence.md), [review](E01-astra-review.md) |
| E02 | Retry authority, local observers and physical capacity | [Evidence](E02-implementation-evidence.md), [review](E02-astra-review.md) |
| E03 | Shutdown admission and stable physical quiescence | [Evidence](E03-implementation-evidence.md), [review](E03-astra-review.md) |
| E04 | Exact resource-grant ownership and resumed metadata admission | [Evidence](E04-implementation-evidence.md), [review](E04-astra-review.md) |
| E05 | Public structured joins, ordered outcomes and parked admission | [Evidence](E05-implementation-evidence.md), [review](E05-astra-review.md) |
| E06 | Wait/timer commit boundaries and cause identity | [Evidence](E06-implementation-evidence.md), [review](E06-astra-review.md), [completed amendment proof](E06-closeout-proof.json) |
| E07 | Start, retention, passive receipts and old-generation cleanup | [Evidence](E07-implementation-evidence.md), [review](E07-astra-review.md) |
| E08 | CI completeness, reproducibility and area handoff | [Evidence](E08-implementation-evidence.md), [machine manifest](E08-evidence.json), [final area review](E08-astra-review.md) |

The nine [registered model suites](qualification-suites.json) contain 216 profiles:
seven new case fragments 198, plus the existing start/retirement models 18. All
meet their expected criteria on E08's frozen tree: 41 normal searches, two positive
controls, 99 reachable witnesses and 74 targeted model mutations. The 43 normal/
positive searches complete with zero queued states. Expected counterexamples are
evidence of their exact named property/ordering and are not production failures.
The final native runtime qualification passes every required display name: 691
ephemeral, 408 core and 47 selected guards, zero additional/skipped/failed rows.
All 42 validator checks pass and five workflow negative controls reject; 1,036
actual owning paths are covered on both PR and master push. CI uses the same
rejecting entry points, exact registry identities and fresh output requirements.
Hosted CI has not run; no push or PR was requested.

E08's [archive](evidence/2026-11-27-E08.zip) retains 1,223 hash/length-verified
entries, including raw TLC/config/source records, runtime TRXs and rejection
evidence. All seven earlier case archives were independently reopened: 1,621
entry hashes/lengths and their tested commit/tree ancestry match. Their results
remain attached to their original cuts, alongside E08's fresh regression run.
The original E08 inventory is 439 physical files /1,829 declarations, 283 active files
/1,141 declarations and 866 unchanged retired dispositions. E08 adds no C#
declarations or model bounds; E06's eight reviewed amendment stages remain complete.

The wait pilot retains its separate scope: twelve historical complementary
observer/profile searches completed at `66f0bc15`; the original six joint searches
remain inconclusive. All 28 current focused/control profiles and six actual runner
classifications are separate fresh executions. The 44 historical comparisons
authenticate 41 semantic/dedicated inputs, two tool/bootstrap inputs and the
common checker execution body, with the exact source-capture block authenticated
and classified separately. The old finite proof keeps its original revision and
bounds. No text here turns two model searches into a checked unbounded C# refinement.

The models deliberately separate logical authority from physical execution,
instance lanes from host ownership, eligible retention count from all live work,
and local observer cancellation from workflow/host cancellation. Each case states
its finite domains, atomic source boundaries, external assumptions and unsupported
claims. Ordinary infinite user work, unbounded generations, effect-safe external
retries, memory/performance, native execution and provider/durable correctness do
not follow from this area record.

The [next durable-area plan](../../../docs/implementation/tla-durable-verification-plan-2026-11-27.md)
starts with inventory and the pending-resume cause/timestamp lineage question.
It is a later plan requiring fresh master/dependency integration, provider and
persistence evidence, and a new reviewed design. E08 prepares that handoff without
starting durable implementation. The [main ledger](../../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md)
retains the case order, synchronization rules and resumable final handoff.
