# Admission timing comparisons

Use the [measurement contract](stage-23-contract.md#measurement-contract)
and the [packaged driver](../../../../eng/qualification/ExecutionResources/compare_packages.py).
Each profile starts on a fresh store, excludes warm-up, and compares
10,000 one-write workflows per arm in five alternating pairs. The
throughput and p95 columns are medians of the five candidate/control
ratios. P95 measures committed start to business output. The candidate
and control package sets, driver digests, processor setting, SDK and
machine are the same as in the [first run](stage-72-pg-unbound.json).
The linked profile records include samples, environment details and
digests of the retained raw timing and statement files.

| Provider and profile | Hosts | In flight | Throughput | p95 | Timing limits | Result |
|---|---:|---:|---:|---:|---|---|
| [PostgreSQL unbound confirmation](stage-72-pg-unbound-confirmation.json) | 1 | 8 | 0.9626 | 1.0530 | ≥0.95 and ≤1.10 | Pass |
| [PostgreSQL host-local](stage-72-pg-local.json) | 1 | 4 | 1.0246 | 1.0732 | ≥0.85 and ≤1.25 | Pass |
| [PostgreSQL distributed](stage-72-pg-distributed.json) | 1 | 4 | 0.8249 | 1.4582 | ≥0.85 and ≤1.25 | **Fail** |

## Unbound confirmation

The [initial comparison](stage-72-pg-unbound.md) had a replacement pair
out of the planned order. An independent repeat of the entire profile
used a fresh warm-up and five uninterrupted alternating pairs with
seeds 242–246. The repeat determines this timing result. Every measured
arm reconciled 10,000 writes with peak eight. Median throughput was
68.07 jobs/s on control and 65.44 jobs/s on candidate. Median p95 was
96.48 ms and 101.60 ms respectively.

All five candidate runs recorded 30 periodic queue checks and 30 worker
discovery statements that referenced the ordinary wait index. No extra
ordinary step statement or permit renewal appeared. Total statement
volume was still higher. The [initial statement analysis](stage-72-pg-unbound.md#statement-accounting)
explains why these measurements cannot determine full drain cost.

## Four local slots

The control uses external pacing. The candidate uses the same pacing
plus four host-local slots. All ten measured arms reached peak four
and reconciled every business write. Median throughput was 38.99 jobs/s
on control and 39.95 jobs/s on candidate. The corresponding p95 values
were 81.93 and 87.81 ms. Do not infer a speed advantage from a small
timing difference on one machine.

The candidate recorded 98–100 SQL statements referencing the ordinary
wait index per 10,000 jobs. Those queries came from scheduler discovery
and periodic due-index checks. There were no ordinary budget queries on
the local step path. Separate queue growth, lock contention and full
delivery drain from these uncontended output measurements. The
[10,000-order run](stage-62-samples.md) illustrates that distinction.

Timing alone cannot satisfy the [full qualification
plan](qualification.md). SQL Server remains experimental.

## Distributed four-slot failure

The candidate missed both budgets in every pair. Median throughput was
32.18 jobs/s versus 39.08 on control. Median p95 was 119.41 ms versus
81.82 ms. All 10,000 writes reconciled in every arm. Median peak body
concurrency was only two versus four on control. The maximum in-flight
population was four, including jobs preparing a dispatch or committing
a result.

In candidate pair three, PostgreSQL attributed 79.57 aggregate seconds
to 10,000 budget row locks and 146.96 seconds to authority reads. The
latter includes both ordinary and non-resource work. There were 7,808
worker discoveries with only five rows returned. These times include
blocking and parallel sessions and must not be added to estimate latency.
The original campaign stopped here. Do not use this build to qualify
distributed limits. The [PostgreSQL changes](stage-72-postgres-locks.md) require fresh package measurements.
