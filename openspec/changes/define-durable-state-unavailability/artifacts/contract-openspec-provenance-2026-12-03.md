# Durable state unavailability provenance

The contract proposes one durable state query requirement. Task 1.2 owns synchronization.

- record rows: 269
- record bytes: 72,265
- record SHA-256: `27a02d390ca2c5242b6c7329df9d0620cf717bd513900761c1e838a46b6907da`
- synchronized operations: 217
- pending canonical operations: 1
- declared new-capability requirements outside the canonical set: 3
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 217 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 1 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 3 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 69
- record bytes: 5,545
- SHA-256: `41ebabd7edb3a6c45b21d4767700a3f25ba6e7a60f019433067854f119c0e8be`

| Capability | Pending | Synchronization owner |
|---|---:|---|
| `management-and-querying` | 1 | define-durable-state-unavailability task 1.2 |
