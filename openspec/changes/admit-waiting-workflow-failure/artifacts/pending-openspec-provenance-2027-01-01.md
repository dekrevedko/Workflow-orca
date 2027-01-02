# Pending failure rule for waiting workflows

Based on `a77c9d85`, whose record is the [lifecycle integration](../../centralize-internal-lifecycle-transitions/artifacts/combined-openspec-provenance-2026-12-31.md). Removing the one proposed addition reproduces its 391 rows byte for byte. The addition awaits independent review and owner approval under [task 1.2](../tasks.md). The [contract packet](contracts.md) holds the paired numbered text.

- record rows: 392
- record bytes: 103,972
- record SHA-256: `56d273d4a37ec39ccb7fb9321985a29cfc28389efd574da8132ccb8d416be7c6`
- synchronized operations: 307
- pending canonical operations: 6
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 307 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 6 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 130
- record bytes: 10,622
- SHA-256: `5627abe3b3e68e5cf8335c85a911cd4a3aaad0befe468fe54aef55117e3c0d76`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-runtime` | 2 | plan-resource-aware-scheduling task 1.2 |
| `state-driven-runtime` | 1 | admit-waiting-workflow-failure task 1.2 |
| `workflow-contracts` | 3 | add-managed-resource-integration task 1.2 |
