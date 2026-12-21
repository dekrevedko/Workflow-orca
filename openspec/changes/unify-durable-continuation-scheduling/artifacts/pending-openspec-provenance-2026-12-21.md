# Pending continuation and DAG requirements

Baseline [e3cbc598](https://github.com/dekrevedko/Workflow-orca/commit/e3cbc5980d5c5ed810179cfc6893f2f5dd58e233). This inventory covers both proposals. Each change owns its own adoption task. Synchronizing either requires a new review of the remaining inventory.

Removing exactly the three scheduling rows and two DAG rows reproduces the preceding 344 rows, 90,880 bytes and SHA-256 `4418d14c67e72623ed38c9d0b20fb87c3bc295bb422cb9b1680f452ff32a9402`. Removing the two proposed capability paths reproduces the preceding 100 paths. The canonical trees and all predecessor dispositions remain unchanged. This record preserves the pending state and grants no implementation or release approval.

- record rows: 349
- record bytes: 91,935
- record SHA-256: `3e740f61a5e8e011ea8da612e4adf6c60523beee2cd0cd3a535e4f68453a87cc`
- synchronized operations: 266
- pending canonical operations: 5
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 266 |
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
- capability directories: 102
- record bytes: 8,280
- SHA-256: `2a40a08341b6ce3d560e65f942e5b8d7ce13fd45a9163990e7a70f77428533d2`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-persistence-and-outbox` | 2 | rebuild-dag-run-projections task 1.2 |
| `durable-runtime` | 3 | unify-durable-continuation-scheduling task 1.2 |
