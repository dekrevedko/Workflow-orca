## 1. Contract adoption

- [x] 1.1 Review the [proposed text](artifacts/contract.md), [design](design.md) and [verification plan](artifacts/verification.md) against live history, retention and provider requirements. Record an explicit adoption decision separately from proposal review.
- [x] 1.2 After approval synchronize `durable-persistence-and-outbox` (2), the numbered amendments, matrix, traceability and provenance. Recompute the remaining inventory including the scheduling proposal if still pending. Obtain independent review of the exact synchronization before source work.

Adoption record and review scope are in the [synchronization inventory](../unify-durable-continuation-scheduling/artifacts/sync-openspec-provenance-2026-12-21.md). Implementation and qualification are separate.

## 2. Verification from history

- [x] 2.1 Capture representative valid and damaged v1 histories, receipt groups and surviving anchors. Prove the current read failure and distinguish missing evidence from a damaged projection.
- [x] 2.2 Implement a deterministic, side-effect-free fold using the existing codec and reducer. Cover multi-record operations, stale receipt replay, exact input and output presence, cancellation, integrity faults and terminal closure.
- [x] 2.3 Add consistent bounded reads, verified plan identity, diagnostics and dry-run comparison of checkpoint and node fields for each provider. Prove normal reads still use the current materialization.

## 3. Offline recovery

- [x] 3.1 Establish isolated maintenance access, backup verification and an exact write allowlist. Reject changed evidence or live owners before mutation.
- [x] 3.2 Implement atomic replacement and idempotent verification in the existing provider boundaries. Inject interruption, lost commit replies and child identity conflicts.
- [x] 3.3 Exercise restart, pending child-start and join duties, cancellation, history retention and stale fences across the supported provider tiers. Prove there are no replay-generated effects.

## 4. Evidence and operations

See the [operator guide](../../../docs/developers/dag-repair.md), [measurements](artifacts/measurements.md) and [SQL drills](artifacts/sql-drills.md).

- [x] 4.1 Measure read, fold, memory and lock costs for small, wide and long histories. Document refusal thresholds and normal-path regression results.
- [x] 4.2 Publish the operator procedure with dry-run, explicit apply, refusal handling and restoration drills. Review the implementation and evidence before integration.
