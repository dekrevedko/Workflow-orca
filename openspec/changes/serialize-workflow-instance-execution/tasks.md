## 1. Reconcile requirements before implementation

- [x] 1.1 Compare the implementation base with PR #74 at 4224315b. Inventory all workflow mutation, dispatch, recovery, maintenance and ingress seams, including DAG child and callback-only paths. Record intervening changes and scope any repeat review.
- [x] 1.2 Reconcile docs/specs 03, 04 CR-018/019/030/031/040–044, 05 EV-032/050/050a/051/052, 06 DU-020–022/030–032/053–056/060 and 16 DR-013/014/019/030–036/038/051/060. Include the scoped-grant requirement and amend the lifecycle table to allow pending cancellation to time out. Document ownership, control authority, priority, turn scope, deadline election and redispatch.
- [x] 1.3 Reconcile 08 composition and DAG independence, 09 MG-010/012/054–058/060–071, 10 provider obligations, 11 performance and 15 observability. Map every writer and replace governance-first locking across release, renewal, resize, cold promotion and management. Specify activity evidence, advanced port rejection and provider lock order. Check proposed numbered edits on the baseline.
- [x] 1.4 Align 12 acceptance, 13 future scope, 17 matrix and declarations, 18 semantics and canonical OpenSpec owners with the reviewed deltas. Preserve public signatures, provider tiers, pinned history and package topology. Reconcile the existing reshape-developer-facing-interfaces terminal and deadline requirements with these additive constraints. After contract approval synchronize `state-driven-runtime` (3), `durable-runtime` (5), `durable-persistence-and-outbox` (4), `management-and-querying` (2) and `quality-and-verification` (1). Update traceability and guard expectations with the reviewed amendment procedure.
- [x] 1.5 Record proposed internal timing bounds, clock fault assumptions, stop evidence and expected failing controls. Obtain independent approval of the exact amended contract and verification plan before product source work. Design review alone does not complete this task.
- [x] 1.6 Before each implementation slice, record its failing tests or distinguishing negative controls on the exact baseline and its independent review target. Keep evidence of already passing behavior.

## 2. Specify and test ownership invariants

- [x] 2.1 Model two workers, stale epochs at equal stream version, control precedence, unknown commit acknowledgement, wake conservation and physical return. Check bounded safety and conditional progress with failing fence and wake mutations.
- [x] 2.2 Pin the earlier #76–#79 workloads and issue-indexed #80–#135 cases plus updated activity, D06, DAG lookup and timer handoff fixtures. Preserve original expectations and record the precise reason for any new schedule.
- [x] 2.3 Add deterministic failing tests for busy admission, one-attempt failure replay, lost-wake eviction, saturation and slow unrelated instances on both engines before changing their paths. Include the ephemeral throwing-item Return variant separately from durable #109.
- [x] 2.4 Add cross-mode tests for synchronous prefixes, long-running callbacks, independent query cancellation, overlapping physical timeout, private state isolation, workflow expiry and force-stop precedence. Cover cancellation before an overdue step, an elected failure or scheduled retry before cancellation and a retained workflow deadline during Stopping. Record which cases already pass.

## 3. Share local ownership and integrate ephemeral execution

- [x] 3.1 Implement activation identity, one-reader turns, bounded work, pending-control and completion delivery, coalescing and atomic retirement in Core. Prove no nested self-wait or global start bottleneck.
- [x] 3.2 Integrate detached dispatch, per-attempt election, physical lifetime accounting and late-result discard. Exercise held transient capacity, cooperative fibers, ordered joins and cancellation without spare body slots.
- [x] 3.3 Route provisional and accepted ephemeral starts, timers, wait matches, retries and management through the owner. Verify early rearm, manual dispatch cancellation, retirement, StopAsync and WaitForSettlementAsync through the public facade.
- [x] 3.4 Re-run ephemeral host lifetime, failure provenance and native publish consumers. Confirm no new public symbols or unbounded reflection.

## 4. Establish provider authority

- [x] 4.1 Define internal grant, epoch, physical dispatch, pending decision, control and receipt representations. Add shared provider tests for exact takeover, authority release, renewal uncertainty, clock rollback after expiry rejection, partition mismatch, blocked database locks and epoch retention. Implement InMemory as the reference adapter.
- [x] 4.2 Add PostgreSQL first-create schema and indexed discovery. Enforce acquisition, expiry, takeover and guarded writes in the transaction containing each mutation. Verify boot reuse, paused packets, lost sessions and old writers.
- [x] 4.3 Implement the same SQL Server contract against its document and relational storage. Verify real lock ordering, deadlock recovery and stale rejection without promoting its support tier.
- [x] 4.4 Fence timer, outbox and continuation claims by attempt on all providers. Reject legacy unfenced operations including public ITimerScheduler paths on new stores. Test same-worker stale release and completion after reassignment, interrupted drains and individual write failures. Verify notification-independent discovery of expired owners.

## 5. Integrate durable advancement and settlement

- [x] 5.1 Route facade, start replay, cold registry lookup, callback-only ingress, pump, timer and DAG child wakes through a compatible owner. Preserve route predicates, DAG FIFO, cold durability and first-response semantics.
- [x] 5.2 Commit dispatch coordinates and existing or fresh deadlines at the defined cuts. Reconcile results after conflict or lost acknowledgement. Preserve absolute workflow deadline through rollover and recovery.
- [x] 5.3 Implement control intent, durable acknowledgement, live token signaling, missed-notification recovery, graceful drain, priority takeover and completion. Exercise cooperative, stalled, expired and forced cases across separate processes. Cover paused and killed workers without deadlines, activity expiry and renewal, exact receipts after revocation, substitution, delayed duplicates and lost acknowledgements.
- [x] 5.4 Enforce exact governance intent, receipt, cancellation-before-grant, protected ambiguity and quarantine before workflow and parent publication. Test #77, #90, #98, #105, #127–#129 and #133 with a live submitter across takeover. Race cold multi-instance promotion and resize against control and deadline in both orders on both stores.
- [ ] 5.5 Prove equivalent coverage before retiring redundant step entry or independent session ownership paths. Verify no writer, including reconciliation and maintenance, can bypass the new authority checks.

## 6. Qualify and document the cutover

- [x] 6.1 Exercise two independent processes on both relational providers with termination before and after dispatch, external submission, append, receipt, publication and acknowledgement. Resume the original process after takeover and prove stale writes and releases fail.
- [ ] 6.2 Run model, provider, concurrency, operator, package, public surface and regression suites on the combined candidate. Reconcile any changed D06 winners, active PostgreSQL cancellation and SQL Server schedules with fresh evidence and negative controls. Run Explicit=true ProtectedStepLeaseRecoveryTests with separate body return, delayed submission and live rollback schedules on both providers. Replace advisory-lock-only RemoteCancellationTests and ActivitySessionRecoveryTests evidence with actual activity.
- [ ] 6.3 Measure hot keys, idle population, steady-state renewal pressure, queue fairness, cancellation delivery, unrelated-key latency and failover under the approved workloads. Run original unpaced invoice and worker-loss checks on identical package bytes.
- [ ] 6.4 Document ownership scope, caller responsibilities, trusted recovery, diagnostics, fresh-store cutover and rollback. Rehearse draining, writer exclusion and restoration with a new incarnation. Record remaining limits and independent verification before proposing rollout or archive.
