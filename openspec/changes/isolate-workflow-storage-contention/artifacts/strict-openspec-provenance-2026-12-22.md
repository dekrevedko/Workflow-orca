# Storage scenarios and synchronized requirements

The [prior record](../../optimize-postgresql-workflow-storage/artifacts/sync-openspec-provenance-2026-12-22.md) at b08f86b6 has SHA-256 `e2ec0721a7dd11e3e9946135c60a033f67bfc1466310c62d2efbe2f06176664d` for its 367 rows. Strict validation flagged three long requirement paragraphs in the [storage change](../specs/durable-persistence-and-outbox/spec.md) and the [canonical spec](../../../specs/durable-persistence-and-outbox/spec.md). Each now has an explicit scenario before the detailed constraints. Removing those scenario headers and conditions and restoring a single space reconstructs the exact earlier paragraphs.

The three synchronized rows below changed only their delta and canonical block hashes. Both sides remain equal. The other 364 rows, normative owners, directory inventories and approval states are unchanged.

| Requirement | Previous block | Current block |
|---|---|---|
| Indexed work selection preserves delivery boundaries | `0aa0e16a13fd30a9adfe6cf5952b68a234759353a65c80b9c77584fd1d36488b` | `31e6f166623ab9bc8dd5a94d512c84bc080c528bc84cb0aaaf03fc6ee59fb25c` |
| SQL Server format replacement preserves obligations offline | `aaeab0870129c2da8de80fa0ca53eff0682a8ab1f7f09ff91cbe027cc7e8f6f3` | `ab9171db0c75991b1339c200f28733fb10ad521a9d6e6258adc22e8c12bb51e4` |
| Server workflow writes isolate unrelated instances | `a3fa92417b85ede748e5e374c3a9b1354de84ff044138d9a4361d9279aa799a3` | `b5b34d26083aa5bbb60f9b6cddd57d10397df26919c57cf9fce69e221d60df89` |

## Provenance

- record rows: 367
- record bytes: 97,364
- record SHA-256: `2997ea63836826d0b7db8dcf92f7bd54171745451a8f8b3e354cf725991de464`
- synchronized operations: 288
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 288 |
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
- capability directories: 113
- record bytes: 9,199
- SHA-256: `2ff0468da4e13eb31a2cca43117caa75cb3839bb64cbf3490d226546e5033aaa`
