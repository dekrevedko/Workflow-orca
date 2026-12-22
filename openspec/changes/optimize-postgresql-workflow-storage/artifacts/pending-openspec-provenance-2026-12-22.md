# Pending provider optimization verification

Base e827b4d9. The [synchronized storage record](../../isolate-workflow-storage-contention/artifacts/sync-openspec-provenance-2026-12-21.md) remains historical. Removing only these two pending additions and their capability directories restores its exact 365 rows, 96,767 bytes and SHA-256 `e764d050c4fce1b156c847d03bf0c9cce9a10ced6634ba6f076d804a8cb75b40` and the preceding 111-directory inventory. All canonical content remains unchanged.

The checkpoint groups operations by capability. [PostgreSQL task 1.2](../tasks.md) coordinates the inventory. [SQL Server task 1.2](../../optimize-sqlserver-workflow-storage/tasks.md) owns its own addition. If one is deferred, refresh the inventory and attribute the remaining pending operation to its open task. Neither proposal authorizes activation.

## Pending rows

- [PostgreSQL workflow optimizations qualify native plans against real decisions](../../optimize-postgresql-workflow-storage/specs/quality-and-verification/spec.md) with delta SHA-256 `5cc62ce911e495513362e0076df49176a6eb43002f655b8ffd29e74ad6c2feb1`
- [SQL Server workflow optimizations qualify protected operations under contention](../../optimize-sqlserver-workflow-storage/specs/quality-and-verification/spec.md) with delta SHA-256 `59bd318f357cd375a4c456806c382531af817df879d6716a068368eceaa4cda4`

## Provenance

- record rows: 367
- record bytes: 97,244
- record SHA-256: `b31508979073a72ba739cf59738ac39d7ab178779396e86c9003fe1bdbbf03b8`
- synchronized operations: 286
- pending canonical operations: 2
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 286 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 2 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 113
- record bytes: 9,199
- SHA-256: `2ff0468da4e13eb31a2cca43117caa75cb3839bb64cbf3490d226546e5033aaa`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `quality-and-verification` | 2 | optimize-postgresql-workflow-storage task 1.2 |
