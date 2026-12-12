# Engine verification provenance

The engine pilots add two verification requirements outside the canonical product specification. All 279 prior records are unchanged, including the pending provider cancellation requirement.

- record rows: 281
- record bytes: 74,813
- record SHA-256: `ff5a5518734e2680f6ef575bda40d218d31f35b030e693cff8ba67d19c1ea6e7`
- synchronized operations: 218
- pending canonical operations: 1
- declared new-capability requirements outside the canonical set: 14
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 218 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 1 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 14 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 73
- record bytes: 5,877
- SHA-256: `caa7d90759f38487e4fa2084927a208433fe92a93f261e008fcc988476c46f17`

| Capability | Pending | Synchronization owner |
|---|---:|---|
| `durable-persistence-and-outbox` | 1 | verify-dag-execution-contract task 5.1 |
