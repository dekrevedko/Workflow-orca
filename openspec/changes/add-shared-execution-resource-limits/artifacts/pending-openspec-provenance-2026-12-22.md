# Resource proposals pending review

The integrated baseline at d2affd49 contains 367 rows in 113 active capability directories. Excluding the three resource proposals reproduces both the 97,364-byte record digest and the directory digest from the [storage checkpoint](../../isolate-workflow-storage-contention/artifacts/strict-openspec-provenance-2026-12-22.md). All 17 canonical files remain unchanged. This checkpoint confers no implementation or semantic approval.

Ten additions belong to v1, three to future integration and two to future scheduling. The runtime total includes both v1 and scheduling. Recompute the remaining counts and task ownership after each independent decision.

## Provenance

- record rows: 382
- record bytes: 100,608
- record SHA-256: `545d7b323e65d48bf440aa357a6eade17e515287afd127df58cfa2fe397c4019`
- synchronized operations: 288
- pending canonical operations: 15
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 288 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 15 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 121
- record bytes: 9,856
- SHA-256: `3d119ad5e8a5e1e1d6f1a8bdd25809626a1d38a05f3d362b1ca34befab779a8e`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `developer-facing-surface` | 1 | add-shared-execution-resource-limits task 1.2 |
| `durable-persistence-and-outbox` | 2 | add-shared-execution-resource-limits task 1.2 |
| `durable-runtime` | 4 | add-shared-execution-resource-limits task 1.2 |
| `quality-and-verification` | 1 | add-shared-execution-resource-limits task 1.2 |
| `runtime-resource-governance` | 3 | add-shared-execution-resource-limits task 1.2 |
| `workflow-authoring` | 1 | add-shared-execution-resource-limits task 1.2 |
| `workflow-contracts` | 3 | add-managed-resource-integration task 1.2 |
