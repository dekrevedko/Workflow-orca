# DAG cancellation synchronization

The provider cancellation requirement and its four scenarios match the delta merged in PR #67 at `36ac1c66`. The other 278 records are unchanged. The nine DAG verification requirements remain outside the canonical product specifications.

SOL and Terra independently reviewed the merged behavior. Both found the synchronization consistent with receipt precedence, the fresh-write gate and historical V1 replay. A retry must pass structural validation. A conflicting retry has a different operation fingerprint. Upgrade writers together because older writers can still accept a redundant barrier. The Lean proofs cover the model under its assumptions. The provider checks cover selected histories.

- record rows: 279
- record bytes: 74,490
- record SHA-256: `b5ef6e620b58ba6b892be6607bc00d90f17dc26fd7ecc63e86b4578136d25991`
- synchronized operations: 219
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 12
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 219 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 0 |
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
