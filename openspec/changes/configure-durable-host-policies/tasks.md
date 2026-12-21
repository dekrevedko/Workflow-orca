## 1. Canonical adoption

- [x] 1.1 Obtain separate adoption decisions for this [contract](artifacts/contract.md) and the [grouping contract](../bound-durable-continuation-grouping/artifacts/contract.md). Agree the [operator table](artifacts/configuration.md), default correction, duplicate rejection and [verification plan](artifacts/verification.md).
- [x] 1.2 After approval synchronize the combined pending inventory for `developer-facing-surface` (2), `durable-persistence-and-outbox` (3), `durable-runtime` (5) and `management-and-querying` (1) with numbered sources, source map, matrix and provenance. This change owns six additions and [grouping task 1.2](../bound-durable-continuation-grouping/tasks.md) owns the other five. For separate adoption recompute the inventory and preserve all unapproved rows. Run strict validation and guards, independently review and checkpoint exact synchronization before implementation.

See the [joint adoption record](artifacts/sync-openspec-provenance-2026-12-21.md) for the separate decisions and the combined synchronization scope.

## 2. Registration and defaults

- [x] 2.1 After the grouping registration checkpoint, add failing external-consumer, registration and startup tests for the entire profile, masked conflicts, omitted values, mutation, ingress isolation and each validation boundary. Port useful retired options cases to the supported surface.
- [x] 2.2 Implement the typed policy, XML documentation, complete duplicate comparison and immutable projection. Consolidate named defaults and internal safety constants by meaning per the [inventory](artifacts/inventory.md). Update only approved API baselines.
- [x] 2.3 Verify public compilation, package ownership, existing default behavior and no alternate mutable worker configuration. Obtain independent review and checkpoint this exact phase.

## 3. Effective behavior

- [x] 3.1 Add failing hosted tests and wire operational, ordinary, recovery, timer and outbox intervals, work limits, diagnostics and transient delays through real consumers. Verify rotation, maintenance and stop under a controlled clock.
- [x] 3.2 Add failing driver tests and supply normal and shared admission budgets for inline and resumed work. Check single-command follow-ups, exhaustion before first admission, progress with sufficient time, control, protected obligations and tighter bounds.
- [x] 3.3 Add failing tests and wire the continuation threshold and capped exponential retry schedule. Use authoritative provider time under exclusion for recorded dates and due checks. Cover opposite clock skew, mixed settings, replacement, grouped failure attribution and independent inbox and delivery evidence.
- [x] 3.4 Test and implement bounded drain and cleanup with an earlier host cutoff, unknown outcomes and conditional release. Verify default and custom timing under stop races.
- [x] 3.5 Independently review and checkpoint the effective behavior with the grouping scheduler and retry tests green.

## 4. Provider evidence and guidance

- [x] 4.1 Exercise distinct limits and expiry on InMemory with same-store competing workers. Verify all outbox lanes, timers, legacy defaults, stale settlement and host isolation.
- [x] 4.2 Run equivalent PostgreSQL tests through real hosted roles with restart, clock precision and provider selection evidence. Correct only attributable discrepancies.
- [x] 4.3 Repeat on SQL Server with independent clients, restart, expiry and attempt fencing. Verify no format migration or tier change.
- [x] 4.4 Publish and compile the public example. Update reference, tuning, upgrade and rollback guidance. Verify the inventory against the implementation, run the evidence matrix and record limits separately from RC qualification.
- [x] 4.5 Obtain independent verification of the final implementation and documentation, check the exact tree and provenance, and checkpoint before any separately authorized publication.

See the [joint implementation and verification record](artifacts/results.md) for executed cases and limits.
