# Adoption of local continuation scheduling and DAG projection recovery

The maintainer authorized implementation after the specifications were ready. Three independent reviews accepted the proposal packet at [1125ef12](https://github.com/dekrevedko/Workflow-orca/commit/1125ef12ea5da7401ac8957ed79a396f66d423c9) after corrections to visit accounting, redispatch after host loss and the InMemory repair boundary. This adoption checkpoint requires separate review of its exact content before runtime work. It does not qualify the implementation, providers or release.

| Capability | Adopted additions | Numbered acceptance |
|---|---|---|
| [Durable runtime](../../../specs/durable-runtime/spec.md) | [Local progress, capacity reuse and notifications](contract.md) | AC-676 through AC-678 |
| [Persistence](../../../specs/durable-persistence-and-outbox/spec.md) | [DAG replay and isolated repair](../../rebuild-dag-run-projections/artifacts/contract.md) | AC-679 through AC-681 |

The [previous pending inventory](pending-openspec-provenance-2026-12-21.md) remains unchanged. Five rows transition from pending to synchronized with identical delta and live canonical block digests. All 344 predecessor rows and 102 capability paths are preserved. The reverse edits in the guard fixture reproduce both earlier capability files, the numbered requirements and the source map. Public declarations and runtime files are unchanged.

- record rows: 349
- record bytes: 92,235
- record SHA-256: `ac6288e2ab1e3b77816df5699d771416cee973578158f78741b39254e11f19ef`
- synchronized operations: 271
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 271 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 0 |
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
