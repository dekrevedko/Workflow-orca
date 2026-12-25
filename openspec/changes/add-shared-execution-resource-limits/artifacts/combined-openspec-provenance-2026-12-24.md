# Stage 2 integration with Durable observation and confirmation

This checkpoint combines the [Stage 2 amendment](stage-23-openspec-provenance-2026-12-23.md)
at `a000a43d` with the [confirmation checkpoint](../../serialize-lease-confirmation-outcomes/artifacts/sync-openspec-provenance-2026-12-24.md)
on master `8e4b0326`. Before the OpenSpec 2.4 wording edits, removing each side's additions
reproduced the other parent's exact operation and directory records.
The host policy, atomic admission and rolling start requirements now
fit the 500-character limit. Each delta and its canonical block changed
together. Only those three pairs of block hashes changed in the record. The reversible resource
amendment now restores master's documents before reversing the confirmation
and terminal observation amendments. All four new master operations and all
ten resource operations are synchronized. Scheduling and managed integration
retain their five pending additions.

The acceptance ledger keeps AC-699 and AC-700 for terminal observation,
AC-701 through AC-706 for ordinary execution resources in the same order
as their six original criteria, and AC-707 and AC-708 for confirmation
recovery. This renumbering changes no requirement or release decision.

## Provenance

- record rows: 386
- record bytes: 102,361
- record SHA-256: `5d18e2b2f55986a6216ab911207b66d5a06e18dcc8d853a8da72e59ca50a0c31`
- synchronized operations: 302
- pending canonical operations: 5
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 302 |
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
- capability directories: 125
- record bytes: 10,194
- SHA-256: `5002d23dabb6ee8a7d818716283d67e0dbe73583fa9e4280e6e54313fbf0aef0`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-runtime` | 2 | plan-resource-aware-scheduling task 1.2 |
| `workflow-contracts` | 3 | add-managed-resource-integration task 1.2 |
