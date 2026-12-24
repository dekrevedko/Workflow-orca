# Pending internal lifecycle transition requirements

Based on the lease confirmation checkpoint at `5aa87e41`. Removing the two proposed additions reproduces the 371 prior records byte for byte. Both additions await independent review and adoption under [task 1.2](../tasks.md). The [contract packet](contracts.md) covers the paired numbered text.

- record rows: 373
- record bytes: 98,978
- record SHA-256: `923fe38726b34c78504b48cccbfe4c711eb2c1ddcac4fee6c40da9b5487e979f`
- synchronized operations: 292
- pending canonical operations: 2
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 292 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 2 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 119
- record bytes: 9,715
- SHA-256: `905c90b911ea2d43c968cae47b535e515854eca947e7294f4d37a9d87a0666ff`

| Capability | Pending | Owner |
|---|---:|---|
| `quality-and-verification` | 1 | centralize-internal-lifecycle-transitions task 1.2 |
| `state-driven-runtime` | 1 | centralize-internal-lifecycle-transitions task 1.2 |
