# Protected execution scenarios for OpenSpec 2.4

This record follows the [canonical adoption](sync-openspec-provenance-2026-12-20.md). The installed-package CI job on `ab2c2f18` reported four descriptions over the strict 500-character limit. Six scenarios now carry the supporting clauses in both the change and its canonical specifications. The original sentences remain in order. The five requirement names, numbered contracts and acceptance obligations are unchanged.

A comparison of the two 344-row records found matching delta and canonical hashes on each affected row. Only those four pairs of hashes changed. The other 340 rows are byte-identical.

| Capability | Clauses moved into scenarios |
|---|---|
| [Durable runtime](../../../specs/durable-runtime/spec.md) | Binding evidence, assessing clean failure, reconciling governance, continuing after quarantine and checking generation boundaries |
| [Persistence](../../../specs/durable-persistence-and-outbox/spec.md) | Intent, receipts, recovery duties and protocol compatibility |

- record rows: 344
- record bytes: 90,880
- record SHA-256: `4418d14c67e72623ed38c9d0b20fb87c3bc295bb422cb9b1680f452ff32a9402`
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
