## Context

[#126](https://github.com/dekrevedko/Workflow-orca/issues/126) exposes a practical failure mode. A crashed worker can leave a five-minute claim behind. Faster polling alone cannot make a live claim eligible. Changing the execution owner's lease would affect fencing across the cluster.

The [inventory](artifacts/inventory.md) follows each of the 18 internal service settings into production. The registration path drops two retry settings and both segment limits. It also accepts otherwise identical profiles with different workflow-event failure limits. Document 16 still names a default of 256 commands while the driver ships 64.

## Goals / Non-Goals

- Give operators one validated snapshot for throughput, recovery, admission, drain and observations. Preserve the default single-registration behavior.
- Keep [grouping](../bound-durable-continuation-grouping/design.md) independently reviewable and integrate its four settings exactly once.
- Make the owner of every audited policy clear. Preserve provider compatibility, authority rules, persisted deadlines, protected dispatch, DAG coordination and Ephemeral scheduling.
- Exclude a generic binder, live updates, a persisted configuration registry, per-workflow host overrides and public access to internal options. No changes to event delivery guarantees or deployment qualification.

## Decisions

### 1. Add one typed policy to the existing worker registration

Use the [public declarations and validation table](artifacts/configuration.md). Before changing the service collection, validate and copy the full profile. Compare normalized values, including overrides masked by another limit. An omitted policy equals explicit defaults. Preserve existing collection equality rules. Callback-only ingress remains worker-free.

Derive the internal hosted options, startup validation, driver budget and pump arguments from this snapshot. Each default has one implementation owner within the dependency graph. Engine defaults may feed hosting through existing internal access. Never add a dependency from the engine or provider onto hosting. Reject conflicting internal projections at startup before background work. Adapt test-only construction to use the same defaults. A second mutable options stream would recreate the current silent disconnect.

### 2. Separate scan frequency, work bounds and claim expiry

- Ordinary continuation polling and producer wakeups remain independent of the expired-owner tick. Preserve initial discovery, rotation, coalescing when busy and prompt refill. Shortening the expired-owner tick cannot shorten ownership or take over early.
- The hosted caller starts with `ContinuationPumpBatchSize` (100 by default). Apply any smaller scheduling allowance first. With grouping, ordinary reads take the smaller of that allowance and B, then the existing W, K, E and provider constraints. For example with batch 20 and B 8, an otherwise unconstrained ordinary read admits at most eight records. Recovery, inbox and promotion keep 20 as their respective input ceilings. For batch 2, B 8 cannot widen a read beyond two. No new sum across these different operations.
- Preserve explicit one-shot caller limits. Outbox settings apply to lifecycle, external workflow events and the Durable-hosted DAG child and ready pumps. DAG discovery, observer pruning cadence, run turns and host node limits remain separately owned.
- Propagate distinct outbox, continuation and fenced timer leases on new requests. Preserve clock, precision, selection, conditional disposition and compatible legacy paths. Existing lease expirations survive rolling restarts. Test all three providers at their existing tiers.

### 3. Keep admission and failure decisions at the driver

Apply normal limits to the worker runtime, including inline entry. Always intersect them with the stricter existing shared-turn bounds for required shared work and follow-ups. Each follow-up remains single-command, with at most three follow-ups, two dispatch opportunities and one immediate retry admission per visit. Keep independent decision, path, control and settlement rules. Check elapsed admission between operations. A one-command limit still permits one command when elapsed time allows it. If mandatory checks exhaust time first, keep a retryable wake, report the no-progress yield and avoid immediate rescan loops. Resume when an eligible host has a viable budget. Never waive the deadline.

A failed drive counts once for its committed position even if grouped. Honor recorded due time and consecutive failures across restarts. Use provider time under exclusion both to establish durable retry dates and to recheck eligibility before entry, even after recovery or a preliminary signal check. Local clocks only schedule work and measure elapsed time. The handling worker applies its threshold to the next attributable failure. Use saturating exponential backoff. Never reclassify an existing poison, skip a due-time check or alter the inbox handoff or event-delivery policy. Operators should keep retry settings consistent across workers for predictable outcomes. A cluster-wide policy registry would add schema and rollout complexity for host-local decisions.

### 4. Keep stop and observation boundaries explicit

Start both stop deadlines at the first stop signal. Close admission, cancel entered work at the drain deadline and budget four more seconds for conditional cleanup. Neither deadline extends the outer shutdown budget. Expiry or abandonment preserves recovery and stale-write protection. A cooperative deadline cannot force user code to exit.

The operational interval also paces scoped reservation maintenance. The stuck threshold affects observations only. Preserve explicit statistics queries. A transient hosted-cycle delay cannot change persisted failure counts or retry dates.

## Risks / Trade-offs

- A short lease can expire during execution. Conditional settlement protects stored state. External recipients still need idempotency. Long leases delay recovery. Tune using measured claim-to-settlement tails with headroom for pauses and database latency.
- Low intervals increase database traffic. Large batches can age claims before dispatch. A tight admission budget can increase durable writes. Verify progress under competing work and measure both throughput and tail delay.
- The duplicate-profile fix rejects formerly silent configuration errors. Name the conflicting registration without exposing payloads. Equal declarations stay idempotent.
- Giving operators access to fencing windows, schema bounds or compatibility defaults would let mixed hosts disagree about persisted meaning. Keep those limits internal. See the [audit](artifacts/inventory.md).

## Migration Plan

1. Review the [numbered amendments](artifacts/contract.md) and six pending blocks with grouping. Obtain separate adoption approval and synchronize with exact provenance before implementation. If grouping is deferred, retain its five pending rows and review a rebased contract before implementation.
2. Implement using the [task ledger](tasks.md) and [evidence plan](artifacts/verification.md). Review each checkpoint independently.
3. Deploy with defaults. Check duplicate callers before rollout. Change one setting family at a time, restart and compare provider observations. Respect grouping's mixed-reader compatibility gate. Roll back settings by restoring defaults and restarting. A binary rollback must satisfy existing provider and grouping compatibility rules. No deadline rewrite or schema change.

## Open Questions

No unresolved API choice in this candidate. Adoption and implementation require separate decisions. Future changes to inbox retry semantics, owner timing, DAG coordination or provider deployment limits require their own evidence.
