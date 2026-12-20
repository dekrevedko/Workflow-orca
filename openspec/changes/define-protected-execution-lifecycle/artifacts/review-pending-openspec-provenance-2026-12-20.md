# Pending protected execution contract amendments

Baseline [35274855](https://github.com/dekrevedko/Workflow-orca/commit/35274855bf0b553741b33aa2cc7d9dfd2e19a0fe). Removing the five proposed additions reproduces all 339 existing rows, 89,492 bytes and SHA-256 `770aa8cb04d683434e51e0a8d4348a5d904277e1a3a1e2fe167b5d0cce794cad`. Removing the three proposal directories reproduces the previous 97 paths. Canonical content is unchanged. All five additions await adoption and synchronization.

This record succeeds the [pending proposal record](pending-openspec-provenance-2026-12-20.md) at `ea9bc579`. Only the five pending block hashes change. All three capability paths, operation names and states are preserved. The contract review in task 1.3 does not authorize synchronization under task 1.4 or implementation under task 1.5.

- record rows: 344
- record bytes: 90,580
- record SHA-256: `84bd54e33bfa4d925241f35cf4882dfe81125e0a73a0f98d323e81cb36cd398b`
- synchronized operations: 261
- pending canonical operations: 5
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 261 |
| `SupersededByApprovedSuccessor` | 48 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 5 |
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

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-persistence-and-outbox` | 1 | define-protected-execution-lifecycle task 1.4 |
| `durable-runtime` | 3 | define-protected-execution-lifecycle task 1.4 |
| `quality-and-verification` | 1 | define-protected-execution-lifecycle task 1.4 |
