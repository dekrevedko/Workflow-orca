# DAG verification provenance

The verification changes add nine test and modeling requirements outside the canonical product specification. The provider cancellation requirement awaits review and synchronization. The prior 269 rows retain their exact hashes.

- record rows: 279
- record bytes: 74,430
- record SHA-256: `919aad295837d7a26bc784cc1ada4a3b7b4c654f24e8a6fecdf22156696b1b9c`
- synchronized operations: 218
- pending canonical operations: 1
- declared new-capability requirements outside the canonical set: 12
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
| `NewCapabilityOutsideCanonical` | 12 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 72
- record bytes: 5,795
- SHA-256: `9d81c40be42cd2c949500f0a630c34810e07da0edf2fd543de5da2e17529c73a`

| Capability | Pending | Synchronization owner |
|---|---:|---|
| `durable-persistence-and-outbox` | 1 | verify-dag-execution-contract task 5.1 |
