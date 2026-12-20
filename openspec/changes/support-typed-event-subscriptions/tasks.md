## 1. Pin the surface and regressions

- [ ] 1.1 Verify both prerequisite changes and the reviewed EV-010/011/070–072, MG-080, document 17 and AC-660–664 amendments. Capture the parked #120 case alongside #84/#85 and existing buffered fanout.
- [ ] 1.2 Add positive/negative consumer and generated metadata fixtures for family declarations, exact typed descriptors, placement, lookalikes, casts, snapshot shape, fifth route and unchanged overloads.

## 2. Author and consume typed interests

- [ ] 2.1 Implement the declaration prefix, closed member validation, membership manifest and selector capture. Verify rejected overlap, old/new family versions and missing generated metadata.
- [ ] 2.2 Add explicit subscription waits and verified concrete payload projection to the shared compiler and interpreter, including scope placement, structural instructions and one-step lifetime.
- [ ] 2.3 Implement Ephemeral activation, bounded local receipts, preflight capacity, owner-serialized consumption and shutdown retirement. Race changed-cause duplicates, caller cancellation and subscriber termination. Consume 4097 sequential events in one long-lived workflow, admit an unrelated event, then verify duplicate handling within the window, replay after eviction and no eviction of unsettled deliveries.
- [ ] 2.4 Implement Durable Init activation after start, pre-Init fanout assignment, cold recovery, rollover and terminal cleanup. Crash on both sides of Init, including a selector failure and a DAG child.

## 3. Deliver and observe

- [ ] 3.1 Implement the new route, membership and subscription revisions, identity-first arbitration and reuse of an optional pending reply with the InMemory provider. Before rollout, persist stable per-delivery identities, binding history, attempt evidence and disposition on every provider under [DU-082](../../../docs/specs/06-requirements-durable-execution.md#du-082-recoverable-event-obligations). Prove independence across early replies, pre-Init fanout, crash and cleanup.
- [ ] 3.2 Implement PostgreSQL transactional membership, fanout and oldest-eligible selection. Verify empty-set and registration phantoms, concurrent terminalization and independent recovery.
- [ ] 3.3 Implement equivalent SQL Server transactions and provider certification. Verify limits, backpressure and exact commit ordering on all stores.
- [ ] 3.4 Bind inline, buffered and pumped matches to the selected nominal member and owner. Race deadlines, losing timers, retries, host loss and incompatible workers.
- [ ] 3.5 Return coherent shared wait snapshots in both modes. Test #129 across match and pending receipt visibility, terminal disposition and backlog metrics.

## 4. Qualify the complete route

- [ ] 4.1 Verify four parked jobs, later excluded subscribers, combined invoice reply and audit delivery, duplicate replays, changed content, wrong family and missing readers. Preserve all four existing routes and acknowledgement outcomes.
- [ ] 4.2 Exercise an application-owned Rebus integration with real transport redelivery, typed mappings, no broker dependency in product packages and a downlevel dispatcher. Record independent invoice idempotency checks.
- [ ] 4.3 Run owner, public surface, AOT and provider suites at a single revision, measure fanout costs, rehearse cutover and obtain independent reviews for both engines before release decisions.
