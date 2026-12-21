# Pending Durable host policies and continuation grouping

Baseline `b3e98dbd`. Removing this proposal's six additions and four capability directories restores the [grouping inventory](../../bound-durable-continuation-grouping/artifacts/pending-openspec-provenance-2026-12-21.md) with 354 rows, 93,391 bytes and SHA-256 `dafb72f66934196926dd60c1e3f2ef73e5cb5bf4068332c7f4a9bd8bd1d4e185`. No canonical or runtime edits.

The fixture tracks totals by capability. [Task 1.2](../tasks.md) accounts for the combined inventory, including [grouping task 1.2](../../bound-durable-continuation-grouping/tasks.md). Grouping owns one surface, two persistence and two runtime additions. Host policy owns one surface, one persistence, three runtime and one management addition. Neither approval is implied. Separate adoption must retain all other pending operations and update this inventory under review.

- record rows: 360
- record bytes: 94,685
- record SHA-256: `e6b0026f785bbb4185c6bedc4077e6b6884057c550f2f8f50c167bfa2b9cea49`
- synchronized operations: 271
- pending canonical operations: 11
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 271 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 11 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 109
- record bytes: 8,852
- SHA-256: `ee97dfa6f8c813238834fe1b8c9d9beb26d855e072d3be11452c1312a6e4fd6c`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `developer-facing-surface` | 2 | configure-durable-host-policies task 1.2 |
| `durable-persistence-and-outbox` | 3 | configure-durable-host-policies task 1.2 |
| `durable-runtime` | 5 | configure-durable-host-policies task 1.2 |
| `management-and-querying` | 1 | configure-durable-host-policies task 1.2 |
