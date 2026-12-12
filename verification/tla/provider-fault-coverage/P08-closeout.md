# P08 final-source qualification

The P00-P07 case implementations and their prepared/committed evidence are recorded
in the [saved area plan](../../../docs/implementation/tla-provider-fault-deployment-plan-2026-12-06.md).
This protocol is committed before final qualification. Its completion record is a
read-only attestation against the exact pushed source, saved outside that source
commit at `.codex-run/provider-fault/P08/final-attestation.json` and summarized on
[draft PR 65](https://github.com/dekrevedko/Workflow-orca/pull/65). A pending or absent
attestation grants no final qualification credit. No merge or release is authorized.

## Freeze and source

Fetch master and the feature ref; reconcile any actual parallel changes. Preserve
the unrelated primary checkout. Freeze the complete tracked Git tree and source
bytes, record HEAD/tree plus NUL porcelain, SDK/OS/tool/image identities, and verify
the exact index again after every source mutation control. Include untracked inputs
if the runner declares them; a clean dedicated checkout is preferred. Never narrow
a runner's declared input set to fit historical evidence.

Record actual Release Compile ownership and test discovery. The reviewed inventory
has 92 baseline rows: 25 P01-P04 primary rows, 49 SQL write-lifetime rows, five SQL
fixture-lifetime rows and 13 P05 rows. This is a selection inventory, not the total
number of test executions. Control flanks, inherited regressions and installed
consumer schedules are additional evidence and retain their actual counts.

## Required gates

Build Release with warnings as errors, pack the exact feed, run all Infrastructure
guards and strict OpenSpec validation. General CI covers the compiled unit,
acceptance, hosting, provider, integration, package, benchmark and coverage gates.
Record actual selection, executed/pass/skip/empty rows, command exits and raw TRX;
do not infer execution from a task checkbox or a green aggregate. A manual CI run
on the frozen feature ref supplies exact-head evidence when PR CI checks out an
integrated merge. Keep both source boundaries explicit.

Inspect every final-source provider-fault workflow job and raw artifact:

- P01 staged native interruption/retry in workflow, DAG and governance domains on
  both providers; P02 no-commit/committed/competitor reconciliation and intent controls.
- P03 catalog/migration readiness, complete journals, digest controls and cold retry.
- P04 actual retained-database restart, native writer attribution and attempt controls,
  49 write-lifetime and five fixture-lifetime rows, and the exact nine failing policy
  rows with 40 other rows and passing flanks. Constructed classifiers earn no native credit.
- P05 both providers' actual queue-loss, stale/duplicate hint and sweep schedules,
  current authority/physical-entry evidence, eight named source controls and flanks.
- P06 fixed preview.4/private candidate cutover retains its named historical producer
  `2bb5e46c`; final harness execution does not turn it into a final-head product.
  The continuation-binding companion uses final-head packages, both native arms,
  ten joined roles and 14 artifact controls.
- P07 uses final-head packages, a genuine retained dump of admitted work, independent
  pre-provider full restore equality, native fences, reconciled admission, ordinary
  A/B plus C publication, four physical proofs, eleven joined roles and 20 controls.
  Require actual quiescence, stopped/joined worker 1, target session/credential fence
  and exact state before worker 2. Report sequential worker participation and the
  preserved passive future scheduler rows. Retain the failed simultaneous-worker
  settlement as an unqualified boundary, without an inferred exactly-once defect.

## Formal reuse and execution

Reuse unchanged finite models for the existing ordering questions. P07's real SQL
backup, role fence and archive restore do not introduce a new modeled ordering
protocol. These models cannot prove SQL COMMIT, network behavior, backup integrity
or production progress. Execute all 60 registered profiles on the frozen source:

| Module | Directory | Profiles | End liveness check |
|---|---|---:|---|
| GrantWake | durable-resource-grant-wake | 10 | yes |
| ContinuationLease | durable-continuation-lease | 11 | yes |
| DagChildJoin | dag-child-join | 19 | no |
| GrantOwnershipProof | grant-ownership-proof | 20 | yes |

Use `scripts/verification/Invoke-TlaModelCheck.ps1` without profile filtering,
the pinned tools, and fresh output directories. Re-evaluate every active global,
module-specific and literal runner input branch; verify its complete emitted
source-manifest set and each byte against the frozen source. Record broader Git
source indexes separately. The expected profile roles total 11 normal, 23 witness,
24 mutation and two assumption checks. Normal searches require positive state
counts, completed exploration and an empty queue; other searches require exactly
their registered invariant/temporal counterexample, native exit and trace.
Timeout, incomplete search, unexpected property or tool failure is never a kill.

## Closeout and limits

Astra 6.3 reviews the exact final source, commands, manifests, raw evidence and
attestation. These are same-authoring-session technical reviews, not outside-author
acceptance. Preserve historical reds and original producer/model attribution.
P04 contains a product SQL exception-precedence correction; this branch is not
verification-only. Earlier public API/owner-acceptance questions remain separate.
After all required gates pass, write the attestation without changing frozen
source, update the draft PR description and retain unique evidence. Release only
owned disposable resources. Production deployment, managed failover, RPO/RTO,
PITR, mixed-version writers, preview migration, post-admission downgrade, independent
review and publication/post-publication release gates receive no implied credit.
