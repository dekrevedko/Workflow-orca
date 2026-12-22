# Pending workflow storage isolation

The base is [045b4caa](https://github.com/dekrevedko/Workflow-orca/commit/045b4caa9b3997cee86d4e0127555f384087f70f). Removing exactly five pending rows and the two delta directories restores the [preceding inventory](../../configure-durable-host-policies/artifacts/pre-rc-openspec-provenance-2026-12-21.md) of 360 rows, 95,345 bytes and SHA-256 `b4de781e84552049508c11071edd91ac871e2bc0315d1e011d55fbe8e93b8b5e`.

The pending provider requirement extends the reshape, durable DAG and SQL Server support chain. Its historical SQL Server predecessor remains synchronized. The [persistence delta](../specs/durable-persistence-and-outbox/spec.md) also adds three requirements and the [verification delta](../specs/quality-and-verification/spec.md) adds one. [Task 1.2](../tasks.md) owns adoption after independent review. The proposed text grants no implementation or activation authority.

## Provenance

- record rows: 365
- record bytes: 96,517
- record SHA-256: `b841bd1b3a6a37b840cdd6f466dadf863f2b05c7021c5005fc8684affb1383fb`
- synchronized operations: 282
- pending canonical operations: 5
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 282 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 4 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 1 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 111
- record bytes: 9,028
- SHA-256: `920ed5c375126a80bc2af59bd48d36f218141551b56d1dbed424d007259cba62`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-persistence-and-outbox` | 4 | isolate-workflow-storage-contention task 1.2 |
| `quality-and-verification` | 1 | isolate-workflow-storage-contention task 1.2 |
