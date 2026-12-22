# Pending bounded continuation grouping

Baseline [ca774fa7](https://github.com/dekrevedko/Workflow-orca/commit/ca774fa7a6c8600d2fe2f9890a0cef9812247066). Removing this change's five additions and three capability directories exactly restores the [preceding inventory](../../unify-durable-continuation-scheduling/artifacts/sync-openspec-provenance-2026-12-21.md) with 349 rows, 92,235 bytes and SHA-256 `ac6288e2ab1e3b77816df5699d771416cee973578158f78741b39254e11f19ef`. No canonical or product file changes. [Task 1.2](../tasks.md) owns the later transition and requires separate review.

- record rows: 354
- record bytes: 93,391
- record SHA-256: `dafb72f66934196926dd60c1e3f2ef73e5cb5bf4068332c7f4a9bd8bd1d4e185`
- synchronized operations: 271
- pending canonical operations: 5
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 271 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 5 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 105
- record bytes: 8,532
- SHA-256: `2a49ecf2a8ba8acaf66797e1e7bc6e446f39438d55f978a51de03594ea57d473`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `developer-facing-surface` | 1 | bound-durable-continuation-grouping task 1.2 |
| `durable-persistence-and-outbox` | 2 | bound-durable-continuation-grouping task 1.2 |
| `durable-runtime` | 2 | bound-durable-continuation-grouping task 1.2 |
