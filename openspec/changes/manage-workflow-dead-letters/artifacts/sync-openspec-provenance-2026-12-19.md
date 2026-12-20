# Event recovery contract synchronization

The [design review](design-review.md) covers the subscription prerequisite and the operator
boundary. Seven additions and two modifications agree with the live contracts. These rows
include one typed subscription requirement and eight dead-letter requirements. Earlier
outbox rows retain their approved historical comparisons. Removing the nine new rows
reproduces all 330 records of the preceding checkpoint. Removing the four new capability
directories reproduces all 93 previous paths. The additional history fixture checks the
current canonical amendments before reconstructing the exact prior documents.
No runtime or provider qualification is implied.

- record rows: 339
- record bytes: 89,492
- record SHA-256: `a03f9789429073c143d5417f4ac168e31c8d0c82c19fccea2ce96d32cde3ffa5`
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
