## Context

[Ordinary step admission](../add-shared-execution-resource-limits/design.md) parks a denied occurrence safely. With many resources a worker can still spend visits discovering that the next action cannot run. Scheduling can reduce those visits once authoritative admission and prompt wake-up are reliable.

## Goals / Non-Goals

Prefer likely executable work before assigning an eligible worker, including a first business visit. Preserve durable acceptance, cancellation, timers, owner recovery, claim bounds, graph dependencies and resource fairness. Exclude speculative reservation, whole-workflow resource planning, host discovery, arbitrary selectors, a new scheduler service and a dependency on managed integration.

## Decisions

1. Record a small optional hint at a committed start or checkpoint for the next known runnable occurrence. Include definition fingerprint, stream version, generation, class, key and optionally the earliest known useful time. A missing hint, branching decision, dynamic operation, stale version or mixed runnable set is unknown. Do not run user code or deserialize unbounded payloads for prediction.
2. Accept starts and assign idempotency keys as today. For a known unavailable first step, retain durable runnable work and return the accepted handle. Never reject a start or block an inline caller waiting for predicted capacity. Preserve controls and deadlines independently.
3. Rank only eligible keys within the existing bounded selection window before leasing a visit. Use host-local signals only for that host. Use bounded cached provider availability for distributed work. Exclude exhausted classes while considering other requests for the same resource. Avoid an extra provider call per candidate. Do not infer global scarcity from one host's worker count.
4. Give the oldest eligible candidate with probable capacity an opportunity. Reserve recurring fair turns for unknown or previously skipped work. A finite skip budget and due fallback force a normal authoritative attempt even with permanently stale hints. Preserve existing ordinary/recovery rotation, per-instance serialization, bounded claim grouping, backoff and DAG node limits. A runnable sibling keeps a workflow eligible. A future resource required after calculation cannot block calculation now.
5. Recheck at dispatch. If capacity disappeared, use the v1 park transition. A newly available resource invalidates its local hint after commit and eligible keys are rediscovered even after notification loss. Control, cleanup and recovery work remain independently serviceable. Saturation on one key cannot consume all workers.
6. Compare baseline and optimized selection with eight continuation workers, two slow permits, eight slow jobs and an unrelated ninth. Then use 10,000 mixed jobs, scarce classes, conflicting host views, a hot tenant and a single worker. Measure visits per useful start, p95 and maximum eligible wait, expired-owner recovery, provider reads, CPU and throughput. Require fewer futile visits without starvation or safety changes.

## Risks / Trade-offs

A false negative delays work. Bound deferral and disable ranking when the estimate is unavailable. A false positive costs a visit and falls back to safe admission. A biased selector can starve older requests. Track oldest eligible age by class and prove bounded opportunities under continuous arrivals.

## Migration Plan

Ship only after separate review behind a host opt-in. Make any optional projection rebuildable and versioned. Disabling it resumes baseline scans immediately with all accepted and parked work intact. No new business state or rate history is necessary.

## Open Questions

Which bounded lookahead and skip budget work for one worker and for many? Is the reduction in futile visits worth the added reads? Require provider measurements before selecting defaults.
