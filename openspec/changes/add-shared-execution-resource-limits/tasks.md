## 1. Contract review and synchronization

- [x] 1.1 Review the [design](design.md#stage-22-review-disposition), [examples](artifacts/examples.md), [provider handoff](artifacts/provider-integration.md) and [qualification plan](artifacts/qualification.md) against `d2affd49`. Specify the frozen stop horizon, preflight result, scope identity and proposed public signatures. Record the candidate amendments below for review before adoption.
- [x] 1.2 Reconcile the combined pending inventory for `durable-runtime` (4). After explicit approval, record post-gate amendments and synchronize exactly ten v1 additions across `developer-facing-surface` (1), `workflow-authoring` (1), `runtime-resource-governance` (3), `durable-persistence-and-outbox` (2), `quality-and-verification` (1) and the two A+B runtime requirements. Transfer the other two runtime operations to [future scheduling task 1.2](../plan-resource-aware-scheduling/tasks.md) and leave the three managed-integration additions pending. Recompute the inventory without adopting either future change.
- [x] 1.3 Reconcile numbered sources 03, 04, 06, 08â€“12 and 15â€“17, capability purposes, matrix, public authoring contract, acceptance IDs, source map, guard baselines and previous decisions. Review the Â§17 compatibility payload, provider lock order and stop/return transitions. Freeze provider-specific performance budgets, review the [verified-stop follow-up](artifacts/qualification.md#verified-stop-follow-up-before-stage-23), validate strict OpenSpec and pending provenance, and obtain independent contract review before implementation. See the [review decision](artifacts/stage-23-openspec-provenance-2026-12-23.md).

## 2. Authoring and policy contracts

- [x] 2.1 Add failing consumer and fingerprint tests for A, B, both, conflicts, repeated step types, invalid placement, missing configuration, unsupported providers and unsafe combinations. Preserve existing opt-out fingerprints.
- [x] 2.2 Implement typed keys, normalized descriptors and role-specific immutable policy catalogs. Exercise dynamic registration, duplicate profiles, readiness, worker capability matching and trim-safe Ephemeral registration.
- [x] 2.3 Add deterministic clock tests for total and per-lane limits, bursts, class caps, oldest eligible order and rate-only configurations. Implement the common decision logic and versioned advanced policy interface with stale and fault diagnostics.

The [Stage 2.3 checkpoint](artifacts/stage-23-implementation.md) implements the Ephemeral host and catalog portions of 2.2 and 3.2–3.3. [Stage 2.6](artifacts/stage-26-host.md) adds Durable worker matching and enables built-in distributed limits. [Durable host-local admission](artifacts/stage-32-local.md) completes the local engine work, including the DAG and worker isolation checks. Each host keeps its own counters.

## 3. Local coordination and execution

- [x] 3.1 Model the grant, wait, return, expiry, admission replay and stop races. Check single-writer authority, no partial grants, conservation, no stale release and eventual progress under stated assumptions.
- [x] 3.2 Implement host-local accounting and cancellation-safe wake registration for both engines. Test timeouts with uncooperative bodies, local restart, drain and distinct hosts.
- [x] 3.3 Cover simultaneous path limits, ForEach membership, DAG children, legacy throttle conflicts, multiple waiters per instance and sibling progress. Verify no capacity wait holds a worker.

The [bounded admission model](../../../verification/tla/ordinary-admission/README.md) checks local and distributed decisions, wait publication, exact replay, stop and stale return under explicit progress assumptions. Both configurations passed and all nine negative controls produced counterexamples. The [v1 review](artifacts/stage-31-review.md) maps the remaining work to existing runtime and provider evidence.

## 4. Durable admission and storage

- [x] 4.1 Define provider decision, lookup, return, wait, reconciliation and due-selection operations. Document transaction boundaries, lock graph, clock floor, indexes, history retention, mixed-version fence and rollback. Extend the integrated access map and conversion plan before introducing schema changes in 4.2 or 4.3.
- [ ] 4.2 Add provider certification cases before implementation. Implement the shared InMemory test model and PostgreSQL transactions. Inject failures at every boundary in the qualification matrix.
- [x] 4.3 Implement SQL Server equivalents with ordered exact-key transaction reservations including absent keys, database time and independent connections. Keep experimental status and reject unsupported configuration before mutation.
- [x] 4.4 Couple confirmation to attempt and physical dispatch authorization. Preserve existing attempt deadlines on re-entry. Test ambiguous commits, fresh dispatches, exact-once charging per decision and rollback of tentative local grants. Test [late host-local policy confirmation](design.md#durable-host-local-eligibility-can-expire-during-confirmation) just before, at and after expiry. A committed but expired decision costs one start and enters no body. Prove that replay cannot extend the window and that a fresh dispatch rechecks policy and limits.
- [x] 4.5 Connect physical activity, return, expiry and approved stop-fence handling. Verify isolated lost activity, live hangs, multiple failures, delayed writes and strict separation from protected execution.
- [x] 4.6 Verify the integrated reservation order across owners, head and authority operations, conversion checks and discovery contracts in the [provider handoff](artifacts/provider-integration.md). Prove disjoint progress with actual workflow appends, catalog initialization, wait cancellation and recovery.

The [Stage 2.4 transaction and evidence](artifacts/stage-24-transaction.md) covers the distributed portion of 4.4 and the provider implementations in 4.2–4.3. [Local confirmation](artifacts/stage-32-local.md) and [provider isolation](artifacts/stage-46-isolation.md) cover 4.4 and 4.6. [Staged rollback and recovery](artifacts/stage-42-recovery.md) covers cold grants, parks, expired-holder reclamation, return and cancellation. Keep 4.2 open for the remaining failure cuts. Task 4.5 uses deterministic activity histories. Live network and process qualification remains in 7.2. Durable host registration now supports both local and distributed limits.

## 5. Durable waiting and wake-up

- [x] 5.1 Commit per-occurrence queue state with continuation disposition. Release the visit, path and owner before waiting. Test the caller-visible owner loss from the raw prototype.
- [x] 5.2 Add bounded oldest-eligible selection with class and lane fairness. Verify cursor progress, non-barging, compatible replacement and inactive partitions under sustained arrivals.
- [x] 5.3 Atomically mark eligible work due, signal the existing scheduler after commit and support timed discovery after loss of every local signal. Test duplicate claims, rate-only eligibility and host loss around the commit.
- [x] 5.4 Reconcile cancellation, branch loss, generation retirement, workflow deadline, terminal cleanup, index repair and shutdown. Prove no ghost grant, missed successor or stale re-entry.
- [x] 5.5 Publish bounded counters, wait reasons, due time, pressure, stale outcomes, renewal uncertainty and possible physical overlap. Verify operational redaction and cardinality.

The [Stage 2.5 wait protocol and evidence](artifacts/stage-25-parking.md) covers the distributed implementation. It exercises order, inactive partition exclusion, cancellation, lost replies, multiple waiting branches, index reconstruction, post-commit signals and replacement scheduler recovery.

The [Stage 2.6 host and recovery record](artifacts/stage-26-host.md) adds mixed arrivals over four rate boundaries, forced exits around the parking commit, real host shutdown and replacement, orphan removal, and unlabelled pressure samples. Branch loss, generation replacement and deadline cleanup use deterministic forks of provider state. Keep the live fault, contention and endurance campaigns in section 7 separate from these checks.

[Coalesced wake-up and PostgreSQL discovery](artifacts/stage-42-recovery.md) cover paging on a single hint and due-work filtering across retained history.

## 6. Documentation and runnable examples

- [x] 6.1 Publish an app guide for A and B, policy selection, splitting long steps and migration. Publish an operator runbook for clock faults, partitions, hung steps, incompatible workers and recovery.
- [x] 6.2 Ship the host-local orders and distributed bank examples with executable assertions, two different named step types and a replacement-host script.
- [x] 6.3 Ship total-rate, per-lane, combined and slow-class examples with virtual-time tests plus a real-time smoke run. Show separate resource keys as a contrast to a sublimit.
- [x] 6.4 Ship the advanced allocation and protected render examples. Document provider-independent extension constraints, effect evidence and when to retain AcquireResources. Run every example against the packaged API.

The [application guide](../../../docs/developers/execution-resources.md), [operator runbook](../../../docs/developers/execution-resource-operations.md) and [packaged examples](../../../eng/qualification/ExecutionResources/README.md) give executable checks for each policy. The [sample results](artifacts/stage-62-samples.md) include the full Durable drain and replacement-host checks. Treat the original [sketches](artifacts/examples.md) as design history.

## 7. Qualification and release

- [x] 7.1 Run the existing #77 controls, #126 isolation case, #76 fairness workload, cancellation, lost acknowledgement and stale-dispatch matrix without weakening any original assertion. Record control failures separately.
- [ ] 7.2 Run the PostgreSQL and SQL Server fault and contention matrix against identified builds. Record provider-specific failures and block unsupported claims.
- [ ] 7.3 Execute the per-provider endurance protocol, reconcile all outputs and queues, archive raw measurements, verify rollback and obtain independent release review. Recheck documentation, OpenSpec and all required solution gates.

[Stage 2.7 live faults and contention](artifacts/stage-27-live.md) records the three successive worker partitions, reverse recovery, three-host ordinary postings and separate protected controls. This is partial evidence for 7.1 and 7.2. The complete matrix and release review remain open.

[Integration with #145](artifacts/stage-2-confirmation-integration.md) records
the combined confirmation races and original #77 workloads under tasks
7.1 and 7.2. See the [ordinary entry investigation](artifacts/second-entry-investigation.md) for the separate controls. The [historical workloads](artifacts/stage-71-controls.md) cover 7.1. The [paired comparison driver](../../../eng/qualification/ExecutionResources/compare_packages.py) measures package overhead for 7.2. See the [first timing campaign](artifacts/stage-72-measurements.md) and [revised measurements](artifacts/stage-72-09386a7c.md) for completed profiles and limitations. The [current package measurements](artifacts/stage-72-69c03229.md) include the revised one-host and three-host results. The full matrix is pending.
