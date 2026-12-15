## Context

Start with [benchmarks](../../../benchmarks/OrcaCore.Benchmarks/README.md), [observer measurements](../../../tools/measure-observer-cost/README.md), [governance recovery](../../../tools/measure-governance/README.md), and the [release workload](../../../docs/v1-acceptance-checklist.md). Historical experiments 606ef0c4 and 94d6866c suggested provider-dependent tail costs. Their timings cannot establish current defaults.

## Goals / Non-Goals

Measure incremental cost, sustained stability and retry tradeoffs. Keep stress runs opt-in. Exclude changes to provider defaults and release support claims.

## Decisions

Use matching builds, seeds, database state and machine settings. Alternate baseline and candidate order, repeat paired runs and keep failures. Predeclare warm-up, steady load, drain duration, concurrency, sample counts and limits before comparing results. Retain individual observations, workload inputs, revisions and provider versions. Separate in-memory diagnostics, PostgreSQL qualification and experimental SQL Server results. Add SQLite only under one active owner.

Measure 10,000 loop iterations at budgets 1 and 256 against the existing 100-iteration correctness case. Count commits, position facts, allocations and time. Track managed heap, process memory, queue age/depth, reads and outstanding leases during steady load and after drain. Exercise shared waits and 63, 64 and 65 distinct attempted observer subscriptions per run. Keep the first usable wake, measure exhaustion and verify recovery after release.

Compare immediate retry, short delay and capped jitter with unchanged attempt bounds. Include 36 concurrent resize requests as a historical comparison, lower and higher loads, cancellation and replay. Report p50/p95/p99 with sample sizes, throughput, failures, retry exhaustion and residual work by provider.

## Risks / Trade-offs

Warm caches and host noise can dominate differences. Report inconclusive results and raw runs. Treat any integrity failure as a correctness issue. Require separate review and new evidence before a policy change.
