# Pre-RC documentation synchronization

The [adoption record](sync-openspec-provenance-2026-12-21.md) retains the original grouping and host policy decisions. This update reorganizes twelve requirements so OpenSpec 2.4 can validate them in strict mode. The active deltas and the canonical documents carry the same scenarios.

| Active change | Requirements reorganized |
| --- | ---: |
| [Bounded continuation grouping](../../bound-durable-continuation-grouping/proposal.md) | 5 |
| [Durable host policies](../proposal.md) | 3 |
| [DAG projection reconstruction](../../rebuild-dag-run-projections/proposal.md) | 2 |
| [Local continuation scheduling](../../unify-durable-continuation-scheduling/proposal.md) | 2 |

All 360 requirement identities, owners and states are unchanged. Of these, 348 records remain byte-identical. The other twelve retain the original obligations and existing scenarios. The [reversal fixture](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/pre-rc-documentation-canonical.json) reconstructs the previous three canonical specifications and ten numbered documents. The earlier DAG approval records remain intact.

## Provenance

- record rows: 360
- record bytes: 95,345
- record SHA-256: `b4de781e84552049508c11071edd91ac871e2bc0315d1e011d55fbe8e93b8b5e`
- synchronized operations: 282
- pending canonical operations: 0
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: yes

| State | Count |
|---|---:|
| `Synchronized` | 282 |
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
- capability directories: 109
- record bytes: 8,852
- SHA-256: `ee97dfa6f8c813238834fe1b8c9d9beb26d855e072d3be11452c1312a6e4fd6c`
