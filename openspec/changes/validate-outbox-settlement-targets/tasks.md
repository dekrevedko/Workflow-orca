# Tasks

## 1. Contract and integration baseline

- [x] 1.1 Reconcile the proposed IDs, caller inventory, provider paths and Stage 2 changes against the integration base. Independently review the [design](design.md), [amendments](artifacts/contracts.md) and [evidence](artifacts/investigation.md).
- [x] 1.2 Adopt the reviewed provider and acceptance contracts, update the source map and synchronize `durable-persistence-and-outbox` (2) and `quality-and-verification` (1) verbatim. Regenerate the applicable guard inventories and provenance, verify current and historical records, and review before source changes.

## 2. Regression evidence

- [x] 2.1 Convert the probe into independent assertions for all defined and undefined targets on ordinary, continuation, DAG and typed and untyped event claims. Capture failing cases against unmodified providers. Include target rejection followed by a legal mark and a duplicate mark.
- [x] 2.2 Prove direct generation-zero settlement without a grant and supplied-incarnation fencing. For redrive test matching, missing and mismatched grants for each writer, destination and incarnation plus stale earlier-generation handles. Cover zero, expired and replaced attempts, entry and destination proof, retry-limit poison, materialization failure, conditional release and cancellation. Record state, retry and claim evidence, attempts, poison details and wake effects.

## 3. Settlement enforcement

- [ ] 3.1 Document the allowed outcomes and rejection semantics on the existing port. Add the shared allowlist, align the reusable test store and apply the rule in InMemory and SQL Server within the current authority boundary.
- [ ] 3.2 Enforce the same policy on both PostgreSQL settlement paths. Prove live rejection writes nothing, expired matching attempts retire correctly, and the ordinary SQL operation adds no round trip.
- [ ] 3.3 On each database prove lock contention and real database-clock expiry for valid and invalid requests. Inject rollback only after retirement commits. Verify stale refusal and successor progress. Cover worker replacement, reply loss, repeat settlement and database reopen. Reconstruct InMemory over the surviving store. Verify grouped and addressed wake behavior and review implementation evidence.

## 4. Historical data and qualification

- [ ] 4.1 Guard instance inspection, archive and purge and all addressed DAG unsubscribe and expiry cleanup paths on every provider. Preserve unrelated progress and current blocker precedence. Test inspection-to-purge changes, retained groups, admission capacity, page wrap and resumed pruning.
- [ ] 4.2 Seed isolated legacy fixtures and verify read-only identification, evidence retention, unrelated progress and absence of implicit resend or cleanup. Document provider-specific inventory and operator recovery steps, compatibility and rollback.
- [ ] 4.3 Run independent provider, hosting, dead-letter, continuation and DAG suites. Demonstrate negative controls for each affected path. Verify no public signature, schema, enum value or dispatch behavior drift on valid inputs.
- [ ] 4.4 Recheck strict OpenSpec with the CI-pinned CLI, canonical and package evidence, inventories and relevant CI jobs. Document exclusions and independently review the closing checkpoint.
