# Worker selection review and local verification

This change builds on the reviewed contract catalog at `4a312ed5`. It requires a fresh matched PostgreSQL schema. A previous deployment must be drained or migrated separately. A schema digest mismatch prevents a mixed binary rollout.

## Findings and verification

Two independent reviewers examined the implementation for both engines and the three providers. Both initially requested changes. Their follow-up reviews were source reviews. The test runs below were separate.

* Worker review found that compensation could emit a continuation without selection coordinates. The materializer now takes the contract binding from the checkpoint when no registry is attached. A managed activation cannot publish an unmarked executable row. The negative write-set test retains the low-level unconfigured provider cases.
* Writer lookup errors no longer imply corrupt bytes. Claims retain their original store incarnation through dispatch, settlement and exceptional release. A replacement store rejects stale settlement even with an identical attempt number. A mapping without a dispatcher grants no writer eligibility.
* A foreign partition cannot take the owner or spend a handoff failure. InMemory now skips a second live claim against the same instance. These findings passed the first independent recheck.
* The parity review found that historical activity could hide eligible recovery work. Selection now checks the partition before any control condition and ignores returned or residual dispatches. Deadlines survive a crash before the first checkpoint. A mismatched signal poisons only its own exact claim before the delayed-drive check. InMemory rebuilds a missing activation when it admits a marked wake. The second reviewer verified those fixes and identified retry starvation under continuous arrivals.
* All providers now place a claimed row at the back of the eligible turn order. Dispatch attempt remains the lease fence. The one-row regression covers repeated retries and continuous fresh arrivals. The first reviewer checked the final rotation and resource notification path. Only the provider can grant a resource ticket after a queued notification. Neither reviewer found an outstanding Ephemeral blocker.

## Coverage and limits

The final local Release runs include 387 Durable and 725 Ephemeral tests, six worker selection tests and 37 hosting tests. CurrentSurface passed 146 tests during this change. The [activation evidence](activation.md) describes the control and reader histories. The [process handoff](pending-start-baseline.md) includes three fresh workers. The [PostgreSQL](pg-selection.md) and [SQL Server](sql-selection.md) measurements describe unsupported prefixes, contention and no-worker diagnostics.

PostgreSQL ran 10 mixed outbox and eligibility tests and 14 eligibility, companion and response-fault tests in overlapping selections. SQL Server ran 26 selection, restart, DAG and response-fault tests, 10 selection and companion tests, and four queued resource schedules. The 5 SQL Server worker selection tests passed again after rotation changed. These counts overlap. Earlier runs exposed missing reader declarations, unqualified raw test claims, and wrappers that hid the new worker port. Their fixtures now use the worker catalog and retain the original protocol assertions.

The reviewed package diff adds only the start deadline and the wait-only lease proof to the advanced protocol surface. The twelve-package source record guard passed. No release, production sizing or full CI qualification is inferred. InMemory turn assignment currently scans the retained outbox for its maximum turn. The SQL Server provider retains its document serialization costs. This evidence covers targeted reruns on a shared Windows host with local database containers.

The final PostgreSQL initialization and reservation rerun passed all six cases. The two native catalog captures agreed on the new worker turn column, its owned sequence and the shifted column ordinals. Each database passed the crash and stale-claim check after the new turn field was bound to the selected row. The final InMemory rerun passed all ten worker, drain and companion cases, including the exact attempt deltas across shutdown. An earlier broad SQL Server process continued on its older binary during these focused runs. Its result is not included as a green full-suite result.
