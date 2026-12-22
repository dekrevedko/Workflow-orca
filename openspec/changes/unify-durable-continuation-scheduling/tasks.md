## 1. Contract adoption

- [x] 1.1 Review the [proposed text](artifacts/contract.md), [design](design.md) and [verification plan](artifacts/verification.md) against the current numbered and canonical requirements. Record the decision on adoption separately from proposal review.
- [x] 1.2 After approval synchronize `durable-runtime` (3), the numbered amendments, matrix, traceability and provenance. Recompute the remaining inventory including the DAG proposal if still pending. Obtain independent review of the exact synchronization before source work.

Adoption record and review scope are in the [synchronization inventory](../unify-durable-continuation-scheduling/artifacts/sync-openspec-provenance-2026-12-21.md). Implementation and qualification are separate.

## 2. Bounded local execution

- [x] 2.1 Add failing deterministic tests for an ordinary admission, expired-owner recovery, zero-backoff retry and the competing workflow in #76. Capture physical entry, failure budget, deadline and winning commit.
- [x] 2.2 Implement the shared follow-up policy and route inline, claimed and recovered yields through it. Preserve caller completion behavior and fresh authority checks. Prove stop and takeover races.
- [x] 2.3 Add one-slot and contention tests for exhausted budgets, cold waits, stale claims and a hot key. Verify local cooperative branches and independent DAG children.

## 3. Host scheduling and notifications

- [x] 3.1 Introduce bounded reservations shared by ordinary claims and recovery. Test partly filled batches and blocked siblings before enabling continuous refill.
- [x] 3.2 Implement refill, cursor fairness, fault observation, backoff, conditional cleanup and bounded shutdown. Exercise cancellation and return processing at full capacity.
- [x] 3.3 Add the coalesced local wake after commit. Exercise disabled, dropped, duplicate, delayed, saturated and wrong-worker signals with an independent periodic fallback.

## 4. Evidence and operations

See the [source comparison and review findings](artifacts/results.md) and [captured measurements](artifacts/observations.json).

- [x] 4.1 Run the provider and multi-host matrix in the verification plan, including mixed versions and rollback. Preserve separate #77 results.
- [x] 4.2 Compare the unchanged invoice workload and timing distribution against the same baseline. Document scheduling, operating limits and the remaining exact-package and RC evidence. Review the implementation before integration.
