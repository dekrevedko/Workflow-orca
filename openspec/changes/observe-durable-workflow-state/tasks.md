## 1. Canonical adoption

- [x] 1.1 Recheck the reviewed proposal, exact numbered insertions and identifier availability against the adoption base. Reconcile any drift before changing contracts.
- [x] 1.2 Adopt MG-085, PR-091, AC-699, AC-700 and both document 17 fragments from [the contract packet](artifacts/contracts.md). Synchronize `developer-facing-surface` (1) and `management-and-querying` (1) verbatim. Verify ownership and preserve historical evidence. Replace pending provenance with reviewed synchronized records and update affected source inventories.
- [x] 1.3 Run strict inventory and synchronization guards, inspect exact diffs and independently review and commit adoption before runtime work.

## 2. Observation implementation

- [x] 2.1 Add failing contract and behavioral tests for both handle shapes, pre-cancellation, unsupported modes, all statuses and initial, replayed and reopened handles. Preserve the independent four regression tests on existing APIs.
- [x] 2.2 Add the inherited member and bind both Durable handle factories to the existing instance. Keep Ephemeral settlement, typed output and DAG behavior intact. Verify public surface baselines and compile the authoring contract.
- [x] 2.3 Implement passive observation using the local hint source, authoritative reads and a controlled one-second recheck. Reuse output observation machinery where safe. Preserve failure details without decoding output. Verify zero execution claims or writes.
- [x] 2.4 Prove subscription ordering, coalescing, missing and incorrect hints, no overlap, cancellation selection, stopping, disposal, delayed reads, query errors, disappearance and cleanup with deterministic tests. Independently review and commit this checkpoint.

## 3. Verification and guidance

- [x] 3.1 Exercise InMemory and real PostgreSQL and SQL Server, including separate observers and executors, remote completion without a hint, cold reopen, cancellation before finalization and a worker-owned rejection. Check final snapshot equivalence with the committed query.
- [x] 3.2 Measure pending read rate, outstanding reads, burst handling and retained subscriptions after completion and cancellation against output waiting. Report scheduling and provider limitations.
- [x] 3.3 Update developer guidance and runnable examples for resultless and unsuccessful workflows, deadlines, retention, fresh handles after restart, exact registration checks and the distinction from physical settlement.
- [x] 3.4 Run strict OpenSpec, public API, behavior, integration and existing output, settlement and DAG regressions. Record evidence and remaining qualification limits. Independently review and commit the final checkpoint.
