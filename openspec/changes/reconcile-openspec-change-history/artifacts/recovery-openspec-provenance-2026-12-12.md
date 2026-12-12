# Recovery planning provenance

Four proposals add 16 requirements outside canonical specs. The 279 earlier rows retain their exact digest. The pending cancellation operation remains with its original owner. No implementation or archival decision is implied.

- record rows: 295
- record bytes: 77,848
- record SHA-256: `8ff31069df8c2540b5e23fe60d8034d542c3f762067861199eea462bf3bbc32e`
- synchronized operations: 218
- pending canonical operations: 1
- declared new-capability requirements outside the canonical set: 28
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
| `NewCapabilityOutsideCanonical` | 28 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 76
- record bytes: 6,156
- SHA-256: `b42c8a3bbc8acb7b9791ad28dd3b35bad3b5a39b86881afc6a66ff572bf52b71`

| Capability | Pending | Synchronization owner |
|---|---:|---|
| `durable-persistence-and-outbox` | 1 | verify-dag-execution-contract task 5.1 |
