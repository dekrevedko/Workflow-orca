# Pending confirmation contract provenance

The two additions are proposed against master 819ba150. Approval of this inventory records proposal review only. Canonical operations remain pending until task 1.2.

- record rows: 371
- record bytes: 98,397
- record SHA-256: `1bd00ec5943b3b366a22b0587bf9a22777753e80897a2c496847d5cdeab270e3`
- synchronized operations: 290
- pending canonical operations: 2
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 290 |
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
- capability directories: 117
- record bytes: 9,537
- SHA-256: `269febea4120e6606ce28ee75a500b87d39551b26b37a63b8ca9a34ccf06008f`

| Pending capability | Count | Synchronization |
|---|---:|---|
| `durable-persistence-and-outbox` | 1 | serialize-lease-confirmation-outcomes task 1.2 |
| `management-and-querying` | 1 | serialize-lease-confirmation-outcomes task 1.2 |
