## 1. Establish selection requirements

- [x] 1.1 Verify the reviewed catalog change, document 17 capabilities and DR-080/DU-081 against AC-657–659. Reproduce #104 for a v2 pending start and an older dispatcher missing a valid type. Preserve malformed-record controls.
- [x] 1.2 Inventory all executable, byte-only, DAG, timer, continuation, inbox, outbox and maintenance paths. Test empty and conflicting capability sets and lack of dispatcher-only inference.

## 2. Apply eligibility before claiming

- [x] 2.1 Build verified boot-local snapshots and nominal live-reader requirements. Cover Ephemeral typed readiness, shutdown and concurrent local delivery through the owner.
- [x] 2.2 Add capability filtering to provider requests and InMemory. Reject unfiltered executable claims and prove eligibility precedes ranking and batch limits.
- [x] 2.3 Implement PostgreSQL filters, repair scans and fair retry selection. Measure a long unsupported prefix with batch size one and simultaneous eligible workers.
- [x] 2.4 Repeat on SQL Server with lock timeout, stale release and reclaim histories. Verify original support constraints.

## 3. Protect all handoffs

- [x] 3.1 Unify inline and background pending starts, ordinary, retry and expired-owner drives. Revalidate exact activation requirements, grant and incarnation. Preserve obligation/wake on local absence.
- [x] 3.2 Propagate exact dynamic reader proof through byte-only match, selected resume, checkpoint and wake. Test a renamed reader, process replacement and late timeout.
- [x] 3.3 Separate busy and stale conflicts from inbox handoff faults. Hold a sibling across the failure threshold, release and verify one committed delivery.
- [x] 3.4 Filter typed outbound dispatch before claim, retain stable event identity on resend, and isolate a permanently corrupt publication from healthy siblings.
- [x] 3.5 Exercise a control-only host through crash, timeout, remote cancellation and recovery with no matching executor. Preserve exact lease disposition, DAG every-host control work and parent wake.

## 4. Qualify

- [x] 4.1 Verify bounded diagnostics for deferral, age and per-version backlog. Demonstrate mixed-version startup, removal and restore with no compatible-worker heartbeat dependency.
- [x] 4.2 Run both engine and provider regressions, record query cost, negative controls and two-process handoff evidence. Obtain independent implementation review before activating subscriptions.
