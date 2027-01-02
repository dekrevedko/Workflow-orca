# Lifecycle integration with shared resources and outbox settlement

This checkpoint combines the [lifecycle synchronization](sync-openspec-provenance-2026-12-24.md)
at `36ae30a9` with master `1f3014f2`, which carries the
[outbox and resource checkpoint](../../validate-outbox-settlement-targets/artifacts/combined-openspec-provenance-2026-12-27.md).
Removing the lifecycle operations reproduces master's exact operation record.
Removing the resource and outbox operations reproduces the record at `36ae30a9`
except for three rows whose text moved into scenarios without changing the words.
Commit `dbf90a62` in PR 145 moved three lease confirmation sentences after the
lifecycle branch was cut. This merge moves one sentence of the
`state-driven-runtime` requirement, because strict OpenSpec 2.4.0 rejects a
requirement body over 500 characters. Its six scenarios remain. The moved rule
still applies to every decision, as CR-082 states without a condition.
The lifecycle amendment now restores master's documents before the outbox,
resource and earlier amendments are reversed. Both lifecycle operations are
synchronized. Scheduling and managed integration retain their five pending
additions.

CR-082 and AC-711 keep their numbers and text. This merge changes no product
source.

## Effect on this change

Read this before starting section 2, 3 or 4.

| Area | On master `1f3014f2` | Consequence |
|---|---|---|
| Core lookup, election and aggregate status | Unchanged since the baseline `5aa87e41` | The [selection](comparison/decision.md) still covers the same Core rules. Its measurements come from `e28dca03` and were not repeated. |
| Protected lease reconciliation and publication | The live reconciliation, recovery, phase and publication policy files are unchanged. Accepting a detached confirmation changed in `d0718e29`. If the parent checkpoint has advanced, the whole decision restarts instead of returning `TokenNotFound`. | The six publication edges remain the parity check. Tasks 3.1 and 3.2 also cover this restart as a revalidation. |
| Requested outbox destinations | PR-093 accepts only Dispatched, Retryable and Poisoned. All three providers use `OutboxStoreRules.IsDispatchOutcome`. | This resolves the target discrepancy recorded in the comparison. Its outbox table describes the earlier behavior. Task 4.2 reuses this check. |
| Outbox expiry after a lock wait and lost settlement replies | `OutboxTargetCertification` now covers both for the existing code on PostgreSQL and SQL Server, with a real lock wait, the database clock, discarded replies and reopened stores | These tests are the baseline for task 4.2. The migration stays withheld until they and the remaining competing-worker schedules pass with the shared policy. |
| Ephemeral terminal status | `WorkflowInstance` publishes a terminal snapshot only after its root state is committed | Task 2.4 refreshes the inventory of status writers and keeps this order. |
| Ordinary resource admission and waits | A Durable yield can carry an admission request and a parked wait | Task 2.5 covers parked admission in the equivalent traces. |

## Provenance

- record rows: 391
- record bytes: 103,776
- record SHA-256: `ad4453b45f91ce659d348b3e9d0b96703d2ea25ce191cac39b6583ba3e970382`
- synchronized operations: 307
- pending canonical operations: 5
- declared new-capability requirements outside the canonical set: 30
- semantic approval eligible: no

| State | Count |
|---|---:|
| `Synchronized` | 307 |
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
- capability directories: 129
- record bytes: 10,546
- SHA-256: `534e0f7a435b74830f6f4a1e3cf91b274a73f9db8cf678fec040671327a1f09c`

| Capability | Pending | Synchronization task |
|---|---:|---|
| `durable-runtime` | 2 | plan-resource-aware-scheduling task 1.2 |
| `workflow-contracts` | 3 | add-managed-resource-integration task 1.2 |
