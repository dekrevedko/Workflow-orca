# Verification coverage progress — 2026-12-06

This records the completed four-area campaign through PR #62. The implementation
merged into `master` as `217e3651dd8cffa227005e9a1e8f9a726fa57953`, with the exact
reviewed tree `43caf20a4fdbd5d84c6937593b8bf15d9f65d9d4`. The original case records
retain their own executed sources, finite bounds, assumptions and limitations.
Later changes to master require their own affected qualification.

## Completed roadmap

All **36 scoped roadmap cases** are complete and merged. Counts include inventory
and closeout gates; they are not counts of independent model theorems.

| Area | Cases | Count | Covered boundaries |
| --- | --- | ---: | --- |
| Ephemeral engine | E00–E08 | 9 | Election, retry/capacity, shutdown, grants, joins, continuations and retention. |
| Durable execution and messaging | D00–D07 | 8 | Resumed metadata, event/timeout authority, leases, step outcomes, replay/checkpoints and lifecycle recovery. |
| Resource governance | R00–R08 | 9 | Atomic admission, FIFO/resize, adoption, wake ownership, physical settlement, quarantine and recovery views. |
| DAG orchestration | G00–G09 | 10 | Integrity, competing starts, admission/receipts, observers, installed recovery and raw creation-time repair. |

The resumable area plans remain:

- [Ephemeral and overall roadmap](tla-verification-coverage-plan-2026-11-27.md).
- [Durable execution](tla-durable-verification-plan-2026-11-27.md).
- [Resource governance](tla-resource-governance-verification-plan-2026-11-29.md).
- [DAG orchestration](tla-dag-verification-plan-2026-12-05.md).

## Merge qualification

Fresh `push` executions on merge commit `217e3651` passed **15 workflows and
88 unique jobs/checks, all on their first attempt**. The 87 checkout jobs used
that exact merge commit; one job aggregated results without a checkout.

The seven owning DAG artifacts contain 47 qualified model profiles and 1,053
exact selected test rows: 704 ordinary, 20 explicit and 329 guards. Their source
index covers all 4,589 tracked paths at that tree. All nine normal model searches
completed with empty queues; the 19 mutations and 19 witnesses produced their
registered violations. These are finite model and executable-boundary claims.

- [Merged PR and published attestation](https://github.com/dekrevedko/Workflow-orca/pull/62).
- [Post-merge checks](https://github.com/dekrevedko/Workflow-orca/commit/217e3651dd8cffa227005e9a1e8f9a726fa57953/checks).
- [Retained post-merge receipt](../../verification/tla/coverage-progress/2026-12-06-217e3651.json).
- [Artifact identities and qualification scope](../../verification/tla/coverage-progress/2026-12-06-217e3651-artifacts.json).

Commissioned Astra 6.2 reviews are same-authoring-session technical reviews. They
do not assert outside-author approval, release acceptance or an unbounded proof.
The receipts predate this documentation commit and attest to the named merge
source; this document does not qualify itself or silently relabel later master.

## Remaining separate scope

There are no unfinished case IDs in these four plans. Further work includes:

1. **Provider faults and deployment:** inventory broader interruption, restart,
   host replacement, readiness and failover boundaries. Targeted application
   process/replacement cases already exist; reuse their actual assertions.
2. **Sustained operating evidence:** deployment configurations, load, performance
   and resource-growth campaigns beyond recorded tests and finite bounds.
3. **Formal assurance:** larger joint state spaces and refinement beyond current
   abstractions. The original joint wait searches remain inconclusive; subsequent
   literal-observer qualifications and their composition argument retain their
   separately completed scope.
4. **Optional historical data repair:** untouched terminal raw `CreatedAt`
   summaries are not bulk-backfilled. The current repair preserves origin and
   heals a drifted summary on a subsequent winning write.

PostgreSQL remains the production provider target; SQL Server remains experimental.
Provider-fault/deployment work is a new area with its own inventory, design gates,
branch, source qualification and saved plan. No release or production operation
is performed by this progress record.

The new area's source audit clarified an attribution: lease-confirmation cases
and CI jobs named database-restart exercise application-worker loss or live
overlap against a running database. Their actual assertions retain that credit; the label
does not establish a database-engine reboot. The new area requires observed boot
identity change and the same durable-store marker for that separate claim.
