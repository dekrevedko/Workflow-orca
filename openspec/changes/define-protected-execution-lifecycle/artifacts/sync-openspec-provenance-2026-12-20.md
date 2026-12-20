# Protected execution adoption

The maintainer approved the reviewed text at `22851599` and authorized implementation following independent adoption review. This record succeeds the [reviewed pending inventory](review-pending-openspec-provenance-2026-12-20.md). All five additions now match their live canonical blocks. The other 339 rows and all 100 capability paths are unchanged. The [reviewed amendments](requirements-audit.md#proposed-numbered-amendments) and [test obligations](verification.md#contract-review-additions) remain the source for this transition. No qualification result is implied.

| Canonical capability | Adopted clauses | Numbered trace | Evidence required |
|---|---|---|---|
| [Durable runtime](../../../specs/durable-runtime/spec.md) | Evidence, lexical exit and composition | CR-081, DU-084, DR-082, CP-034, MG-083 and document 17 | AC-671 through AC-674 |
| [Persistence](../../../specs/durable-persistence-and-outbox/spec.md) | Disposition across separate commits | PR-082, DU-084, MG-083 and OB-092 | AC-672, AC-673, AC-675 |
| [Verification](../../../specs/quality-and-verification/spec.md) | Placement and certainty | Document 12 | AC-671 through AC-675 |

- record rows: 344
- record bytes: 90,880
- record SHA-256: `b8765c13131d33ea57e94c4cd2e3a80995a1ccc55b302f2ce518210ad393d95a`
- synchronized operations: 266
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 266 |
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
- capability directories: 100
- record bytes: 8,119
- SHA-256: `5bf1c6660554377e0dda07a4529c63330e485d5143098d33521c05be62172d4e`
