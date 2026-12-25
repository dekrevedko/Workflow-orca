# Pending outbox settlement contract provenance

The three additions are proposed on dbf90a62. Removing them reproduces the preceding 371 records. Canonical adoption is pending [task 1.2](../tasks.md). No changes to the canonical contracts or runtime have been made.

- record rows: 374
- record bytes: 99,171
- record SHA-256: `3c8a153a3fd05acf845bc70390d834742777e178b00bf87f97fed969aca48a16`
- synchronized operations: 292
- pending canonical operations: 3
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 292 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 3 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 119
- record bytes: 9,711
- SHA-256: `6619be55101a3b8dc00dfbffc0bd7161fd6bc437cbd1a87d5e0052297cc59bf1`

| Pending capability | Count | Synchronization |
|---|---:|---|
| `durable-persistence-and-outbox` | 2 | validate-outbox-settlement-targets task 1.2 |
| `quality-and-verification` | 1 | validate-outbox-settlement-targets task 1.2 |
