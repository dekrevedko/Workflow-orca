# Outbox settlement integration with shared execution resources

This checkpoint combines the [outbox synchronization](sync-openspec-provenance-2026-12-24.md)
at `de177f47` with the [resource and confirmation checkpoint](../../add-shared-execution-resource-limits/artifacts/combined-openspec-provenance-2026-12-24.md)
on master `eccee41d`. Removing either side's operations reproduces the other
parent's exact operation record. The outbox amendment now restores master's
documents before the resource, confirmation and terminal observation
amendments are reversed. All three outbox operations are synchronized.
Scheduling and managed integration retain their five pending additions.

PR-093 and AC-712 keep their numbers. Master added AC-701 through AC-706, and
no identifier overlaps. No requirement text changed on either side.

## Provenance

- record rows: 389
- record bytes: 103,195
- record SHA-256: `52771cee32a6e70df14b2a7da43ee1c0c0dbd21b579f244ef5c4bc8718542c07`
- synchronized operations: 305
- pending canonical operations: 5
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 305 |
| `SupersededByApprovedSuccessor` | 49 |
| `SupersededByOwnerAuthorizedCandidate` | 0 |
| `PendingAddition` | 5 |
| `PendingAddedCanonicalConflict` | 0 |
| `PendingModification` | 0 |
| `PendingRemoval` | 0 |
| `NewCapabilityOutsideCanonical` | 30 |

- canonical capability directories: 17
- record bytes: 686
- SHA-256: `0163103eb1f0e1575f1134caf60f59e790df4941833a96f6ffc5d890a5ed51d6`
- capability directories: 127
- record bytes: 10,368
- SHA-256: `97db121aee4f9b37e45b1447a5f53e2c72278539b02cd9e1ab87deea63305f7e`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-runtime` | 2 | plan-resource-aware-scheduling task 1.2 |
| `workflow-contracts` | 3 | add-managed-resource-integration task 1.2 |
