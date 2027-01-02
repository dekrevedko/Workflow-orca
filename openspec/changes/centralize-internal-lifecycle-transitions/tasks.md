## 1. Contract, baseline and implementation choice

- [x] 1.1 Review [contract amendments](artifacts/contracts.md), [decision examples](artifacts/decisions.md) and the [shared evaluator design](design.md) with one independent reviewer. Reconcile active branches and provisional IDs before adoption.
- [x] 1.2 After approval, synchronize `state-driven-runtime` (1) and `quality-and-verification` (1) with the numbered criteria, source map, post-gate registry and provenance evidence. Preserve purpose and all prior owners. Verify zero pending operations and review the checkpoint before source changes.
- [x] 1.3 Inventory every in-scope writer and classify decisions, projections, replay and effects. Pin baseline behavior, calls, allocations and contract-derived expectations. Record disagreements separately. Require a negative control for each lifecycle.
- [x] 1.4 Freeze the [comparison plan](design.md#compare-three-implementations-before-migration), baseline, workloads, measurement tolerances and independent matrices. In isolated builds, prototype direct Stateless 5.21.0, a thin adapter over the same package and the internal immutable evaluator. Reproduce the ignored-trigger and failed-entry controls.
- [x] 1.5 Compare exact actions, reasons and effects for workflow, confirmation and outbox schedules. Include duplicate guards, stale checks, ownership transfer, lost acknowledgements, real database restarts and retained InMemory recovery. Probe ordinary and typed MarkAsync for Claimed, Pending and undefined targets on each provider. Withhold conflicting edges for separate resolution. Record any early rejection with its smallest reproducer.
- [x] 1.6 Measure surviving candidates against the control for code and change size, allocations, resident memory, throughput and per-sample p95 decision latency under concurrent instance load. Publish and execute the three local Windows portability cells. Retain raw evidence and identify unavailable cells separately from NF-033 release qualification.
- [x] 1.7 Record the three verdicts, require complete local portability results for the selected candidate and obtain one independent review of the selection. Require explicit package approval and a provenance plan for a Stateless choice. If evidence is inconclusive or no candidate qualifies, retain the baseline and leave the migration tasks open.

See the [candidate comparison and evidence](artifacts/comparison/decision.md).

## 2. Selected implementation and shared workflow lifecycle

- [x] 2.1 Integrate only the reviewed choice from 1.7. Verify shared decision semantics and inspection in Core and Provider.Abstractions. Update dependency and package evidence for an approved package or verify linked source for the internal evaluator. Check assembly boundaries and native build constraints without exposing new public types or friends.
- [x] 2.2 Exercise identical independent vectors at both assembly boundaries. Require duplicate configuration rejection, no-match refusal, ambiguous guard detection even with the same target, order independence, distinct invalid-input and valid-but-unmatched reasons, concurrent read isolation and immutable inspection with stable identities and no guard calls. Validate every target and test negative, sparse and out-of-range enum domains against the supported index shape. Verify repeated `CanTransition` agrees with `Decide` and only permitted decisions expose targets.
- [x] 2.3 Express the existing Core table once through the evaluator. Cover the Core state and trigger product, terminal outcomes, CR-030 priority at equal deadlines, illegal triggers, invalid values, cancellation acknowledgement and pending final cleanup. Compare the read-only query and typed decision against independent expectations.
- [ ] 2.4 Route Ephemeral eligibility and authorized application through the selected decision. Exercise runnable siblings, last blocker, wake, repeated controls and late completion without changing aggregate status derivation. First refresh the writer inventory against [master `1f3014f2`](artifacts/combined-openspec-provenance-2026-12-31.md#effect-on-this-change).
- [ ] 2.5 Align Durable command eligibility with the shared rules. Compare equivalent Ephemeral traces, committed events, stale versions, cold replay and rejected inputs. Include [parked ordinary admission](artifacts/combined-openspec-provenance-2026-12-31.md#effect-on-this-change). Prove no extra I/O or repeated business invocation and review this slice.

See the [Core rules evidence](artifacts/core-rules/evidence.md) for 2.1-2.3.

## 3. Protected lease reconciliation

- [ ] 3.1 Enumerate persisted obligation phases, evidence variants and precedence. Characterize active ticket loss, ambiguous work, quarantine, verified release, legacy ID correction and pending owner publication. Include the [restart when a parent checkpoint advances](artifacts/combined-openspec-provenance-2026-12-31.md#effect-on-this-change).
- [ ] 3.2 Declare protected disposition rules with the same evaluator used by Core. Demonstrate reuse without a second matching algorithm. Keep the six confirmation publication edges as an independent parity check. Test fresh and retained owners, concurrent confirmation, transfer and interrupted publication on all three providers. Preserve winning evidence, capacity and successor tickets. Review independently.

## 4. Outbox settlement

- [ ] 4.1 Freeze the claim-state, attempt, kind, entry, worker, time and requested disposition matrix. Test supersession, expiry followed by clock rollback, explicit release, failed publication, materialization failure and poison separately. Take the accepted destinations from PR-093.
- [ ] 4.2 Share one in-process outbox policy across InMemory and SQL Server, reuse the existing PR-093 destination check instead of declaring a second one, and verify PostgreSQL conditional settlement against the same independent expectations. Preserve SQL-side enforcement without a preflight read. Retain transactional predicates, claim retirement, wake replacement and per-attempt failure accounting. Exercise actual post-lock expiry and lost settlement replies on each SQL provider with competing workers and reopened-store assertions. Record image digests and server versions. Review independently.

## 5. Verification and closeout

- [ ] 5.1 Run the cross-engine and provider matrices, real database restart schedules, failure injections and bypass controls. Compare the selected implementation’s rule inventory with the independent expectations and identify missing or bypassed rules. Tag AC-711 tests and remove its coverage waiver only when this evidence is complete. Report decisions removed, remaining enforcement sites, allocations, store calls and before/after evidence. Reject slices with unexplained drift.
- [ ] 5.2 Document how to add a guarded rule and inspect the frozen definition. Record policy ownership, extension rules and verified exclusions. Run strict OpenSpec, provenance, resource inventories and affected suites. Record limitations and independently review the exact closing checkpoint.
