# Stage 1 disposition record

[Inventory before changes](stage1-inventory.md) · [Task ledger](../tasks.md) · [Source map](../../../../docs/normative-source-map.md)

## Scope

The local integration checkpoint is `e827b4d9b20381a27a3a506b7ff49a274799a181`. Its ancestor `045b4caa9b3997cee86d4e0127555f384087f70f` was GitHub master at review. The five candidate task files are identical between these revisions. The baseline canonical synchronization guard passed. The [provenance checkpoint](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/openspec-provenance-checkpoint.json) records 365 rows, 96,767 bytes, SHA-256 `e764d050c4fce1b156c847d03bf0c9cce9a10ced6634ba6f076d804a8cb75b40`, and zero pending canonical operations. The integration branch has 43 active change identities, three archives and 17 canonical capabilities.

## Delivery evidence

Each linked task file identifies the contract, implementation and review sequence. The PRs merged to master and the corresponding issues are closed. The merge commits are ancestors of the pinned integration checkpoint. No external issue state changed during this review.

| Change and issue | Merge and evidence | Decision |
|---|---|---|
| [Retention](../../add-ephemeral-terminal-retention/tasks.md) [#1](https://github.com/dekrevedko/Workflow-orca/issues/1) | [PR 7](https://github.com/dekrevedko/Workflow-orca/pull/7) `fa88986a`, [ownership review](../../add-ephemeral-terminal-retention/artifacts/task-3-3-ownership-independent-review-verdict-2026-10-17.md) | Close 5.4. The later branches used the preceding merge as their base. |
| [Host shutdown](../../add-ephemeral-host-shutdown/tasks.md) [#2](https://github.com/dekrevedko/Workflow-orca/issues/2) | [PR 8](https://github.com/dekrevedko/Workflow-orca/pull/8) `7895262a`, parents `fa88986a` and `e9fc4c7f`, [review](../../add-ephemeral-host-shutdown/artifacts/section-3-independent-review-verdict-2026-10-19.md) | Close 4.1 and 4.2. The implementation binding was retained and assessment followed on its own branch. |
| [Native assessment](../../assess-ephemeral-native-aot/tasks.md) [#3](https://github.com/dekrevedko/Workflow-orca/issues/3) | [PR 9](https://github.com/dekrevedko/Workflow-orca/pull/9) `026d506f`, parents `7895262a` and `b6cbf4a3`, [assessment binding](../../assess-ephemeral-native-aot/artifacts/task-2-approval-binding-2026-10-21.json) | Close 3.1 and 3.2. The next master delivery was `af0b29f5`. Support was reviewed separately. |
| [Native support](../../support-ephemeral-native-aot/tasks.md) [#13](https://github.com/dekrevedko/Workflow-orca/issues/13) | [PR 14](https://github.com/dekrevedko/Workflow-orca/pull/14) `82811cd4`, [whole assessment](../../support-ephemeral-native-aot/artifacts/whole-aot-independent-review-verdict-2026-10-28.md) | Already complete. Preserve its bounded support claim. |
| [Failure and settlement](../../expose-ephemeral-failures-and-settlement/tasks.md) [#16](https://github.com/dekrevedko/Workflow-orca/issues/16) | [PR 18](https://github.com/dekrevedko/Workflow-orca/pull/18) `893ca34e`, [publication review](../../expose-ephemeral-failures-and-settlement/artifacts/task-4-2-independent-review-verdict-2026-11-08.md) | Already complete. Keep the existing source and approval chain. |

Git merge bases for PRs 8 and 9 are `fa88986a` and `7895262a` respectively. The five completed boxes reproduce the three exact task blobs from the old archival draft `c7ab6976`. Its independent verdict `a72c2595` covers tree `08e73173aa1f07de90736e03b21c8cf34737b3ba` only. Fourteen capability delta files across the five records have since changed. The current source map assigns archival and reference updates to separate maintenance. No records moved. Task 2.2 remains open for review of the new archive batch. All other completed changes remain active owners or evidence until individually reviewed.

## Bootstrap and outstanding work

[Bootstrap](../../bootstrap-orcacore-spec-baseline/tasks.md) records historical and recurring guidance. Retain its original task wording and open status.

| IDs | Disposition and owner |
|---|---|
| 1.1 | Repository maintainers deliberately tracked OpenSpec at `ba2478e9`. The local skill directory remains untracked. Preserve the original conditional policy. |
| 1.2 | Ongoing. Reviewers verify source and documentation against each proposed change. |
| 2.1 and 2.2 | Ongoing. Capability owners keep deltas synchronized and changes bounded. |
| 3.1, 3.2 and 3.3 | The foundation, runtime, events, persistence and management specs all appear together at the first tracked baseline. Their presence cannot establish the requested historical build order or separate delivery boundaries. Leave that claim unverified. |
| 3.4 | Standing scope rule for the event prototype and saga owners. No new product feature is approved here. |

[SQLite](../../add-sqlite-durable-provider/tasks.md) remains with the provider workstream. [Performance qualification](../../qualify-runtime-performance-and-contention/tasks.md) remains with the benchmark workstream. The isolated storage trials do not satisfy its full matrix. [Protected lifecycle 4.1](../../define-protected-execution-lifecycle/tasks.md) requires fresh 12-hour campaigns on the actual candidate packages. No campaign is credited here. The separate ordinary resource, managed integration and predictive scheduling drafts are outside this integration tree.

## Integrity

The canonical synchronization guard recomputed the same 365 records, byte count and digest as the baseline above. No canonical operation was pending before or after reconciliation. The [amendment registry](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/post-gate-amendment-path.json) retained Git blob `1fd31871eba3f38e605372f9233a79d209a05e52`. No canonical or delta requirement changed. The five candidate identities each resolved to one active directory, and the links to local evidence resolved. The [inventory](stage1-inventory.md) preserves the original task state.

The mandatory two-host regression for #77 adds one active test file and one declaration. The [test inventory](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/section-07-r-declaration-crosswalk.json) and [task 7.20](../../reshape-developer-facing-interfaces/tasks.md) now record 795 sources and 2,743 declarations. Historical dispositions and passing credit are unchanged.

On the pinned integration tree with the local Stage 1 changes, `openspec validate --all --strict` passed all 60 items. The Release Infrastructure lane passed all 329 tests with no skips, including canonical synchronization. The initial runs identified the missing test inventory entry and stale task 7.20 total. Both were corrected before the successful run.

After recording these checks, 68 boxes remain open across five active changes. These cover SQLite (49), performance qualification (9), bootstrap (8), protected lifecycle endurance (1) and this change's archival decision (1). This count includes ongoing guidance and deferred work.
