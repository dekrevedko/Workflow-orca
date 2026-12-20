# OpenSpec 2.4 strict validation for ownership and event contracts

The [previous review](sync-openspec-provenance-2026-12-19.md) remains pinned.
Twenty long requirements now use shorter statements or explicit scenarios.
The stale failure write scenario belongs to external publication recovery,
so earlier outbox changes retain their original scenario sets.

Two independent reviews reproduced the new record from the previous record
and the paired canonical and delta blocks. Only the two block hashes changed
in 21 synchronized rows. All operations, requirement names and states remain
unchanged. The history fixture restores all eight previous canonical files
byte for byte. This record covers contract synchronization only.

- record rows: 339
- record bytes: 89,492
- record SHA-256: `770aa8cb04d683434e51e0a8d4348a5d904277e1a3a1e2fe167b5d0cce794cad`
- synchronized operations: 261
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 261 |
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
- capability directories: 97
- record bytes: 7,864
- SHA-256: `ddf0256f95f97de93115495baa2addc36f005b91a4844cc673fbc24b2162b804`
