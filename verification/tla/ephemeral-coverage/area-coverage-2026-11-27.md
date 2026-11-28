# Ephemeral verification area coverage

Status: E00–E07 complete; E08 implementation and final qualification in progress.
Branch: `codex/ephemeral-tla-coverage-plan`. Entry master for E08 is `2e1afcc2`;
the final E08 evidence will record the tested tree and latest synchronization.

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
| E08 | CI completeness, reproducibility and area handoff | [Design](E08-ci-closeout-test-design.md), [design review](E08-astra-design-review.md); final execution review pending |

The nine [registered model suites](qualification-suites.json) contain216 profiles:
seven new case fragments198, plus the existing start/retirement models18. They
include normal searches, explicit positive controls, reachable witnesses and
targeted fault controls. Expected counterexamples are evidence of their named
property/ordering and are not production failures. The current runtime baseline
has691 ephemeral,408 core and47 selected guard rows, plus independently executed
qualification-validator and trigger-rejection checks. E08 will requalify these
on its integrated frozen tree; earlier case results remain attached to their
actual commits and archives.

The wait pilot retains its separate scope: twelve historical complementary
observer/profile searches completed at `66f0bc15`; the original six joint searches
remain inconclusive. Current focused controls and runner rejection checks are
separate fresh executions. Input/tool/checker compatibility can justify carrying
the old finite proof, with source-capture changes classified separately. No text
here turns two model searches into a checked unbounded C# refinement.

The models deliberately separate logical authority from physical execution,
instance lanes from host ownership, eligible retention count from all live work,
and local observer cancellation from workflow/host cancellation. Each case states
its finite domains, atomic source boundaries, external assumptions and unsupported
claims. Ordinary infinite user work, unbounded generations, effect-safe external
retries, memory/performance, native execution and provider/durable correctness do
not follow from this area record.

The [next durable-area plan](../../../docs/implementation/tla-durable-verification-plan-2026-11-27.md)
starts with inventory and the pending-resume cause/timestamp question. E08 prepares
that handoff without changing durable runtime behavior. Hosted execution status
must be stated separately from local proof and CI configuration.
