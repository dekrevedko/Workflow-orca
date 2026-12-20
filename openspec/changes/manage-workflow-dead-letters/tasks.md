## 1. Establish the recovery boundary

- [ ] 1.1 Verify DU-082 evidence from typed subscription task 3.1 and the worker-selection and catalog contracts. Prove stable delivery, original order, exact binding history and sibling isolation through crash and cleanup.
- [ ] 1.2 Define the advanced provider port, immutable command and episode records, bounded query and failure taxonomy under MG-081–082. Add negative application, Ephemeral, DAG and continuation surface checks.
- [ ] 1.3 Bind each external workflow publication to an immutable destination or mark it ineligible for operator resend. Verify assigned route proof through dispatcher replacement. Persist a positive failure limit per publication and verify exact failure counts at the threshold across restart, reclaim and manual dispatch.

## 2. Persist episodes and protect retention

- [ ] 2.1 Implement InMemory poison, undeliverable, settlement, audit, command receipt and capacity transitions. Preserve external side-effect uncertainty and independent original outcomes.
- [ ] 2.2 Implement indexed PostgreSQL episode and command transactions, ordered locks, revision comparisons, generation fencing and recoverable wakes. Race an empty page, duplicate commands and provider failure.
- [ ] 2.3 Implement equivalent SQL Server behavior. Certify current support tiers and fail startup on missing capabilities or incompatible schema.
- [ ] 2.4 Extend provider maintenance checks to all live references and resolution history. Verify dead-letter disposition during cleanup, archive and purge races, including shared payloads.

## 3. Expose safe operator actions

- [ ] 3.1 Implement scoped queries and lookup, cursor validation, role enforcement, denied-access auditing, payload protection and bounded metrics. Prove no cross-scope metadata or payload leakage.
- [ ] 3.2 Bind inbox redrive to original recipient, occurrence or subscription, matching revisions and owner fence. Cover full targets, pre-Init copies, rollover, prior consumption and cancellation during recovery. Verify fenced WaitId capture, no-next-wait cleanup, one capacity release, preserved shared interest and rejection of old generation-blind writes.
- [ ] 3.3 Implement external publication redrive with destination evidence, claim fencing and downstream safety checks. Exercise lost send acknowledgement, delayed stale senders, producer completion, expired evidence and dispatcher replacement after scheduling.
- [ ] 3.4 Implement reasoned resolution and idempotent response recovery. Race redrive, resolution, terminal cleanup and operator permission loss under multiple hosts. Resolve an unbound reply or start against concurrent binding without cancelling a separate start.

## 4. Qualify deployment

- [ ] 4.1 Run AC-665–670 across both engine boundaries and every Durable provider. Inject failures before and after poison, administrative commit, wake, match and dispatch. Preserve earlier typed-event and execution-owner regressions.
- [ ] 4.2 Rehearse transport acknowledgement and duplicate delivery, restricted operator procedures, backlog alerts, storage growth, cutover and rollback with unresolved evidence. Document the conservative refusal cases and obtain independent implementation review.
