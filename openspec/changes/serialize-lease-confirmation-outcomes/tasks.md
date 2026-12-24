## 1. Contract adoption

- [x] 1.1 Reconcile the Stage 2 boundary, confirm numbered IDs, secure approval for the exact amendments and prepare the post-gate registry record.
- [x] 1.2 Adopt MG-086, DU-089, PR-092, AC-707 and AC-708 from [the contract packet](artifacts/contracts.md) in docs 06, 09, 10 and 12. Synchronize `durable-persistence-and-outbox` (1) and `management-and-querying` (1) verbatim. Refresh the source map, registry and provenance evidence, verify all targets and independently review this checkpoint before runtime edits.

## 2. Reproduction and decision rules

- [x] 2.1 Add deterministic tests holding a live owner past provider acceptance on InMemory, PostgreSQL and SQL Server. Demonstrate the existing exception and capture the token, winning ID, ticket group, versions and pending repair.
- [x] 2.2 Define a pure confirmation result and repair decision with typed reasons. Cover the MG-064 matrix, invalid transitions, normal release, stale versions, replay, conflicting IDs, missing authority and partial receipt controls.
- [x] 2.3 Carry the typed conflict and verified outcome through fresh and retained paths. Preserve the accepted result on proven owner contention and revalidate on turnover. Verify zero second releases, no owner theft and no contention retry loop.

## 3. Provider recovery

- [x] 3.1 Verify InMemory recovery after service reconstruction on the same backing store, including owner-held replay, cancellation, deadlines, terminality and pending cleanup exclusion.
- [x] 3.2 Verify PostgreSQL with independent hosts, process interruption before and after each commit, lost reply, waiter promotion, retained evidence and cold recovery.
- [x] 3.3 Verify SQL Server with the same failure cuts and assertions under contention, including lock order and stale writer rejection.
- [x] 3.4 On all three providers interrupt before acceptance and run recovery without a caller. Assert continued quarantine, occupied capacity and no invented confirmation. Retry with the same ID and token as a test case. After acceptance interrupt before and after checkpoint publication and require convergence without caller retry. Exercise distinct tokens competing for an ID, two IDs for one token, repeated takeover, wrong generation, mismatched holder, unverified evidence and a successor already using the pool. Confirm one release and one matching recorded disposition.

## 4. Integration and verification

- [x] 4.1 Document call results, retry with the same identity, delayed diagnostics and restart guarantees. Keep existing API and operational defaults.
- [x] 4.2 Run resource, lifecycle, composition, posting and provider suites. Retain separate pre-commit and post-commit evidence and requalify both on the combined Stage 2 tree. Regenerate affected inputs and pins from that tree, including #77 controls.
- [x] 4.3 Run strict OpenSpec and repository checks, record scope and outstanding qualification, independently review the implementation and verify the exact committed tree.
