## 1. Contract adoption

- [x] 1.1 Obtain the maintainer's adoption decision on the independently reviewed [design](design.md), [numbered amendments](artifacts/contract.md), [configuration](artifacts/configuration.md) and [verification matrix](artifacts/verification.md). Record the approved defaults and compatibility policy separately from proposal review.
- [x] 1.2 After approval synchronize `developer-facing-surface` (1), `durable-persistence-and-outbox` (2) and `durable-runtime` (2), numbered requirements, matrix, source map and provenance together. Verify the preceding inventory, run strict validation and guards, and independently review and checkpoint that exact synchronization before source work.

See the [joint adoption record](../configure-durable-host-policies/artifacts/sync-openspec-provenance-2026-12-21.md) for the separate decisions and the combined synchronization scope.

## 2. Configuration and common claims

- [x] 2.1 Add failing external-consumer and registration tests for defaults, validation, immutable copies, conflicting repeats, host isolation and effective running values. Preserve existing hosted policy, source and package guards.
- [x] 2.2 Implement the four typed properties, XML docs, validated copy, duplicate comparison and single configuration path. Update exactly the authorized API baseline and compile the documented sample.
- [x] 2.3 Add the internal opt-in contract and shared certification cases for distinct keys, extra rounds, all bounds, mixed resolution, malformed records, contention and expiry. Keep existing store calls compatible and assert the selected path.

## 3. Provider parity

- [x] 3.1 Implement and certify atomic grouped selection in InMemory including checked staging and same-store contention.
- [x] 3.2 Implement and certify PostgreSQL grouped claims with the existing continuation gate, locked-head progress, ordinary worker interop and query plan evidence.
- [x] 3.3 Implement and certify SQL Server grouped claims inside the state document transaction, with capability filtering, independent repair and restart tests.

## 4. Scheduler integration

- [x] 4.1 Write deterministic admission and settlement regressions including overlapping callers, seven blockers, released extras, a duplicate fallback and a single-row read with a blocked sibling, partial failure and an invalid store response. Demonstrate the pre-change gap.
- [x] 4.2 Implement reservations, negotiation, bounded grouping, handoff and independent settlement. Verify single-worker source rotation, no busy spin, control service, drain, cancellation, deadline, takeover and protected cleanup.
- [x] 4.3 Verify PR-080 rollout prerequisites, tagged, untagged and mismatched same-stream contention in both orders, rejection of incompatible overlap, mixed compatible workers, loss of a claim reply, partial settlement and recovery on each relational provider. Run corresponding process-local tests on InMemory and retain #76, #77 and #126 coverage.

## 5. Qualification and operations

- [x] 5.1 Publish the reviewed [operator guidance](artifacts/configuration.md), typed example, settings reference, rollback and diagnostic instructions in the repository's developer documentation. Run sample and documentation checks.
- [x] 5.2 Run the provider, hosted and performance [verification matrix](artifacts/verification.md), recording actual selected paths, workload comparisons, failure evidence and qualification limits. Obtain independent implementation review before integration. Keep release qualification separate.

See the [joint implementation and verification record](../configure-durable-host-policies/artifacts/results.md) for executed cases and limits.
