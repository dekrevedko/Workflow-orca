## 1. Review and establish the baseline

- [x] 1.1 Reconcile the current provider and SQLite plans with the proposed contract map. Independently review the exact design, deltas, migration boundaries and proposed dependencies before adopting requirements. Record the pending inventory, successor and immutable historical provenance.
- [x] 1.2 Synchronize `durable-persistence-and-outbox` (4) and `quality-and-verification` (1) with approved numbered requirements, capability deltas, traceability map, support disclosures, synchronized provenance and acceptance guards. Validate, review and checkpoint before product work.
- [ ] 1.3 Freeze a reproducer, trial order, environment, plan capture and pass criteria. Reproduce admission and same-key races on the predecessor. Record disjoint and conflicting schedules separately.
- [ ] 1.4 Add failing behavior checks for SQL Server pool observations and isolated starts, plus PostgreSQL interleaved snapshot and InMemory waiter detachment failures and a cross-store outcome comparison. Keep resource-table contention reporting separate.

## 2. Make pool inspections side-effect free

- [ ] 2.1 Route pure SQL Server pool and evidence reads through a consistent detached read. Use one PostgreSQL snapshot and isolate InMemory waiter arrays at all ingress and egress points. Prove unchanged revisions and correctness with concurrent grant, release, evidence and confirmation changes.
- [ ] 2.2 Retain mutation and failure behavior for expiry, promotion and reconciliation. Complete real-store, review and checkpoint checks for this independent change.

## 3. Build an isolated SQL Server candidate

- [ ] 3.1 Map every snapshot field, consumer, query, lock, foreign key, maintenance operation, document-specific fault trigger, restart assertion and retained proof to the target. Review exact key, collation, isolation, time and index choices against PostgreSQL outcomes.
- [ ] 3.2 Create a complete fresh schema with an incompatible-format guard, digest-bound journal and schema integrity probes. Keep ordinary registration on the predecessor until the whole candidate is certified.
- [ ] 3.3 Compare keyed creation and unique-insert strategies with controlled barriers on real SQL Server. Prove same-key exclusion, empty-range independence, canonical ordering, restart on drift and correct storage errors.
- [ ] 3.4 Implement start, aggregate-kind collision, authoritative stream append, exact head, checkpoint lineage, tail reads and position-only commits. Test takeover, cancellation, deadline and ambiguous commit schedules.
- [ ] 3.5 Use shared store pins and ordered per-binding reservations on both servers. Test unrelated installed and absent wait keys. Implement catalog, route predicate, event admission, frozen membership, start-or-deliver, handoff and subscription changes with byte-exact deduplication and transaction-level fault injection.
- [ ] 3.6 Implement indexed work, timers and atomic disposition with existing selectors, eligibility, fairness, active-stream exclusion, generation and receipt fencing. Test locked prefixes, partial settlement and expired owners, metadata drift, conditional selectors and mixed or direct callers.
- [ ] 3.7 Move projections, operational queries, retention, redrive, audit and protected recovery to keyed access. Verify maintenance cannot drop a live obligation.
- [ ] 3.8 Connect DAG collision checks, notifications, observer pruning, offline repair and governance validation to the same transaction and keyed records. Pass run identity into the guard and verify typed duty rows and full maintenance inventory. Preserve the separate resource and governance stores. Review the complete role and checkpoint before cutover work.

## 4. Preserve existing data

- [ ] 4.1 Define supported source fingerprints, backup and restore proof, writer inventory, exclusion mechanism and fail-closed atomic activation manifest and checks on every opening or writing path. Exercise unsupported, damaged and incomplete stores.
- [ ] 4.2 Build the offline importer for an empty target with restartable copy, independent replay and exact data, order, evidence and capacity reconciliation. Validate raw shape, counts, independent DAG heads, sequence high-water marks, original bytes and fresh authority before activation. Exercise interruption at every durable boundary.
- [ ] 4.3 Rehearse a populated cutover under fresh authority, including lost replies, outstanding protected work, deduplication, stale callbacks, owner replacement, missing proof, stale handles on either side of reclaim, clock rollback and pre- and post-acceptance recovery. Review and checkpoint the operator procedure.

## 5. Qualify and activate

- [ ] 5.1 Run comparative independent and same-key profiles, retained history, pressure, repeated 96-start tests in one schema and real multi-host recovery. Publish every outcome, resource use, plans, wait chains, p95 and p99 with sample sizes and support limitations.
- [ ] 5.2 Run complete provider, package consumer, hosting, DAG, governance, fault and deployment suites. Port all predecessor triggers and restart inspections to the new records. Verify PostgreSQL and InMemory behavior and record any independent gaps. File-provider qualification remains with the SQLite proposal.
- [ ] 5.3 After independent review, activate only the complete compatible target, verify all registration paths reject mismatches, refresh documentation and rehearse restoration. Checkpoint without changing support tier. Track governance storage and PostgreSQL contention follow-ups separately.
