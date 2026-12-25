# Durable terminal observation synchronization

[Approval and task ownership](post-gate-amendment.json) and [numbered amendments](contracts.md) apply to the following two additions. The [pending checkpoint](pending-openspec-provenance-2026-12-23.md) has record digest `a1b5254b9b49003721a28a8a4601d89ffb8112c1a2bd6ec5196c8371d1760bf2`. Only the two pending states and their canonical block hashes changed. The other 367 records are identical. The historical content inventory is verified through the reversible canonical edit fixture.

| Capability | Identical delta and canonical block SHA-256 |
|---|---|
| developer-facing-surface | `276f3d8a2a48b73d28a0255536f8fa2cc246980fc9d29f93d1630fb3dd632640` |
| management-and-querying | `a4cd5ee08e0e230e06d9efa007274e5f1b7545070bd79afd0ed32e836bfc51cf` |

## Provenance

- record rows: 369
- record bytes: 97,919
- record SHA-256: `77be59a7b70393babea9fdab4043dfa1288fabdfb0a27a95529342ec018de813`
- synchronized operations: 290
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 290 |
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
- capability directories: 115
- record bytes: 9,358
- SHA-256: `dacfb55db3e836228ca6ae4fb2d6f234f267312f193dd3e9a56f513fe3902bf8`
