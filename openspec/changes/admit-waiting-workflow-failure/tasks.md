## 1. Contract

- [x] 1.1 Review the [contract amendment](artifacts/contracts.md), [evidence](artifacts/evidence.md) and [design](design.md) with one independent reviewer. Recheck the provisional numbers.
- [x] 1.2 After owner approval, synchronize `state-driven-runtime` (1) with CR-083, AC-713, the source map, the post-gate registry and the provenance evidence in one checkpoint. Change no product source. Review the checkpoint before task 2.1.

## 2. Core rule and Ephemeral behavior

- [ ] 2.1 Add `Waiting` with `Fail` to `Failed` in the Core table and the independent matrix. Keep the `Fail` cells of `Pending`, `CancellationRequested` and all five terminal statuses empty. Show that the matrix tests fail without the rule and with any extra `Fail` rule.
- [ ] 2.2 Add Ephemeral behavior tests for every AC-713 case that applies, including work that fails after a resource grant, a retry delay and an event, an uncommitted `Delay` continuation that stays retryable, equality with the deadline and a cancellation accepted while `Waiting` is stored. Assert the stored status at the decision, because the public status can differ. Keep a failed branch step waiting for its join, and do not change any engine difference listed in the evidence. Require a negative control for the deadline check, the cancellation check, the terminal check and a discarded failure. Review before lifecycle task 2.4 routes `Fail`.

## 3. Durable conformance, after PR 161 and with lifecycle task 2.5

- [ ] 3.1 Add Durable tests for the AC-713 cases that apply. Cover failure after confirmed release, lease loss while waiting at the root and in a branch, a resume fault that backs off and quarantines without `Failed`, a stale version, a deadline reached just before the commit, cold replay, parking, and a failure elected before each control, with and without a stored owner record. Show that the failure handlers refuse `CancellationRequested`.
- [ ] 3.2 Run one shared table of step failures that end the instance against both engines and compare status, authored location, occurrence and the number of terminal records. Compare each engine's code and message with its own behavior before this change. Run the provider cases on InMemory, PostgreSQL and SQL Server. Record any difference as a finding before changing either engine.

## 4. Closeout

- [ ] 4.1 Run strict OpenSpec, provenance and the affected suites. Tag the AC-713 tests and remove its coverage waiver only when tasks 2.1 through 3.2 are complete. Update the guides if they describe these transitions. Record limits and review the closing checkpoint independently.
