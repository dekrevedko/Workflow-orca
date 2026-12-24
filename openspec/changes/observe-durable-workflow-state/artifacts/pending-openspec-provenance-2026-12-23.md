# Durable observation proposal provenance

Compared with the [strict storage checkpoint](../../isolate-workflow-storage-contention/artifacts/strict-openspec-provenance-2026-12-22.md) at daee3f5a, removing these two pending additions reconstructs all 367 prior rows byte for byte. The canonical capability and content inventories are unchanged. [Task 1.2](../tasks.md) owns synchronization of both additions. Neither is approved for implementation by this record.

| Capability | Requirement | Delta block SHA-256 |
|---|---|---|
| [developer-facing-surface](../specs/developer-facing-surface/spec.md) | Workflow handles expose durable terminal snapshots independently of output | `276f3d8a2a48b73d28a0255536f8fa2cc246980fc9d29f93d1630fb3dd632640` |
| [management-and-querying](../specs/management-and-querying/spec.md) | Durable workflow termination is passively observable | `a4cd5ee08e0e230e06d9efa007274e5f1b7545070bd79afd0ed32e836bfc51cf` |

## Provenance

- record rows: 369
- record bytes: 97,799
- record SHA-256: `a1b5254b9b49003721a28a8a4601d89ffb8112c1a2bd6ec5196c8371d1760bf2`
- synchronized operations: 288
- pending canonical operations: 2
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 288 |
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
- capability directories: 115
- record bytes: 9,358
- SHA-256: `dacfb55db3e836228ca6ae4fb2d6f234f267312f193dd3e9a56f513fe3902bf8`

| Pending capability | Count | Synchronization |
|---|---:|---|
| `developer-facing-surface` | 1 | observe-durable-workflow-state task 1.2 |
| `management-and-querying` | 1 | observe-durable-workflow-state task 1.2 |
