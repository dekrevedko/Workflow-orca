# Synchronized workflow storage isolation

[Task 1.2](../tasks.md) adopts four [persistence requirements](../../../specs/durable-persistence-and-outbox/spec.md) and one [verification requirement](../../../specs/quality-and-verification/spec.md). The [source map](../../../../docs/normative-source-map.md#independent-workflow-storage) connects them to PR-024a, PR-088 through PR-090 and AC-693 through AC-696. SQL Server remains [experimental](../../../../docs/production-readiness.md#sql-server-workflow-storage). Qualification and activation are separate tasks.

The [pending inventory](pending-openspec-provenance-2026-12-21.md) at `3c3f179cb6da843c571292a3faaacc8726db3be5` has 365 rows, 96,517 bytes and SHA-256 `b841bd1b3a6a37b840cdd6f466dadf863f2b05c7021c5005fc8684affb1383fb`. The five pending rows now match their live canonical blocks exactly. Three earlier owners of `First-release provider ownership and schemas are exact` point to the new canonical hash. Reshape and durable DAG remain superseded. SQL Server support becomes superseded. The other 357 rows and both directory inventories are unchanged.

## Provenance

- record rows: 365
- record bytes: 96,767
- record SHA-256: `e764d050c4fce1b156c847d03bf0c9cce9a10ced6634ba6f076d804a8cb75b40`
- synchronized operations: 286
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 286 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 0 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 111
- record bytes: 9,028
- SHA-256: `920ed5c375126a80bc2af59bd48d36f218141551b56d1dbed424d007259cba62`
