## 1. Deferred adoption

- [ ] 1.1 First qualify baseline step parking, release signalling and independent discovery. Measure wasted visits and agree the lookahead, skip budget and acceptance thresholds before adopting this change.
- [ ] 1.2 After separate approval, synchronize the two scheduling additions to `durable-runtime` (2), numbered driver requirements, acceptance criteria and review evidence. Recompute pending owners jointly with [v1 task 1.2](../add-shared-execution-resource-limits/tasks.md) without authorizing unrelated changes.

## 2. Selection and safety

- [ ] 2.1 Build failing tests for accepted first starts, full and stale resources, uncertain dynamic steps, mixed siblings and one-worker control progress. Assert prediction never consumes starts or grants.
- [ ] 2.2 Prototype bounded checkpoint hints and compatible selection before a visit. Measure the read budget. Keep start idempotency, grouped claim limits, DAG dependencies, delivery identity and authoritative admission unchanged.
- [ ] 2.3 Add age and skip protections, baseline fallback, disablement and missed-wake recovery. Test restart, worker replacement, backoff, hot classes, provider outages and continuously inaccurate estimates.

## 3. Evidence and documentation

- [ ] 3.1 Ship a runnable eight-worker ninth-job sample, a mixed 10,000-job replay and an operator guide with fallback and troubleshooting.
- [ ] 3.2 Compare against v1 under matched seeds on each target provider. Report visits per useful start, tail and maximum age, throughput, CPU, storage cost and control latency. Require independent review and a rollback drill before enabling.
