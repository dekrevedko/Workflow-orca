## 1. Define the experiment

- [ ] 1.1 Inventory existing benchmark, observer, retention, governance and PostgreSQL qualification tools. Map reused measurements and identify gaps against the release checklist.
- [ ] 1.2 Freeze input datasets, seeds, provider versions, thresholds, measurement intervals, paired run order, resource limits and integrity checks. Define the raw results format and repeat commands.

## 2. Add opt-in workloads

- [ ] 2.1 Extend the durable coherent-load workload to 10,000 iterations for budgets 1 and 256. Preserve progress bounds and commit/fact assertions.
- [ ] 2.2 Measure shared waiters, distinct subscription limits, stalled recipients, first-usable wake retention, release and recovery under the current admission rules.
- [ ] 2.3 Run sustained ingress and drain. Sample allocations, heap and process memory, throughput, backlog, outstanding leases and final integrity.
- [ ] 2.4 Exercise immediate, short and capped randomized retry schedules in isolated candidates. Check exhaustion, exact replay, cancellation and final pool accounting at multiple concurrency levels.

## 3. Compare and report

- [ ] 3.1 Repeat paired runs on PostgreSQL and experimental SQL Server with an in-memory control where applicable. Preserve failures and report variability, latency distributions, resource trends and pressure limits.
- [ ] 3.2 Publish reproducible commands, raw evidence references and provider-specific conclusions. Open a separate proposal for any justified production policy change.
- [ ] 3.3 Once a real SQLite candidate exists, run the applicable single-owner profiles and link results to SQLite task 7.4. Keep the earlier provider reports independently usable.
