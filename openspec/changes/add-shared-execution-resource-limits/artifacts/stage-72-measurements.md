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
| [PostgreSQL host-local](stage-72-pg-local.json) | 1 | 4 | 1.0246 | 1.0732 | ≥0.85 and ≤1.25 | Pass |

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

The [initial unbound comparison](stage-72-pg-unbound.md) has a sequencing
caveat. Timing alone cannot satisfy the [full qualification
plan](qualification.md). SQL Server remains experimental.
