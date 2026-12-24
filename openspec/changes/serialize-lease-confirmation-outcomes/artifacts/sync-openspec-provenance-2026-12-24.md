# Durable lease confirmation synchronization

Adoption follows the [approved contract packet](contracts.md) and [amendment record](post-gate-amendment.json). The [canonical edits](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/lease-confirmation-canonical.json) identify the seven exact changes and reverse them against the preceding checkpoint. Only the two confirmation entries change in the [pending inventory](pending-openspec-provenance-2026-12-24.md). All 17 capabilities and the full numbered package were checked. Document 15 keeps the existing reconciliation observations.

Stage 2 at b1740096 retains the earlier pre-acceptance correction. Its IDs and master were checked for the five proposed additions. Integration must preserve both regressions and resolve the separate AC-699 and AC-700 overlap.

- record rows: 371
- record bytes: 98,517
- record SHA-256: `7b8682589ee71c03f794ee52f531545baec9f56c585982ad42b977e23577b73c`
- synchronized operations: 292
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 292 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 0 |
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
