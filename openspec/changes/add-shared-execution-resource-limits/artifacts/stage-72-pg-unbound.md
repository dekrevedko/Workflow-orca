# Unbound PostgreSQL comparison

The [measurement contract](stage-23-contract.md#measurement-contract)
compares each build to the same pre-feature control. The
[observations](stage-72-pg-unbound.json) include the two feed identities,
package and driver hashes, environment, raw result summaries, file digests,
excluded runs and the estimator inputs. The per-job timing and SQL files
are retained in the local campaign directory.

## Conditions and result

The [driver](../../../../eng/qualification/ExecutionResources/compare_packages.py)
ran 10,000 jobs per arm on PostgreSQL 17.10, one host, eight workers,
eight jobs in flight and no configured limit. Each run used a new database
and a single business write per job. The control was `b158355e` and the
candidate was `f2ffd925`. Both used .NET 10.0.14 and the same six-processor
runtime setting. Each measured arm reported 10,000 entries, 10,000
business inserts and a reconciled ledger.

Warm-up is excluded. The first timed pair overlapped unrelated provider
tests. Before seeing its candidate result, the pair was excluded and a
repeat was scheduled with seed 242 and the same binaries. Both original
observations remain in the record. The repeat ran last, before the next
profile. The repeat used the same control-first
order as the replaced pair. Seeds 246 and 242 therefore both ran control
first in chronological order. The medians below are provisional until an
uninterrupted alternating series confirms the result.

| Seed | First arm | Jobs/s control | Jobs/s candidate | p95 control (ms) | p95 candidate (ms) |
|---|---|---:|---:|---:|---:|
| 243 | Candidate | 67.24 | 64.19 | 97.73 | 103.19 |
| 244 | Control | 67.42 | 65.36 | 96.73 | 101.31 |
| 245 | Candidate | 67.97 | 65.46 | 96.60 | 101.96 |
| 246 | Control | 67.71 | 65.48 | 96.70 | 101.49 |
| 242 | Control | 67.80 | 65.43 | 96.56 | 101.63 |

Median candidate/control throughput was 0.9651 against a minimum of
0.95. Median accepted-to-output p95 was 1.0525 against a maximum of
1.10. Both timing budgets passed. The comparison uses unrounded
per-pair ratios. Timing ends at business output.

## Statement accounting

Each candidate recorded 30 or 31 scheduler discovery queries referencing
the ordinary wait index and the same number of periodic due-index checks.
There were no ordinary grant, return or renewal statements on the
unbound step path. The scheduler still incurs background work. Total
recorded statements were about 3.49–3.52 million per candidate and
2.84–2.87 million per control, including connection resets and transaction
commands. The candidate processed substantially more continuation claims
during the measurement interval. Business output alone does not measure
the cost of draining the remaining work.

Treat this as a timing pass for this profile only. The complete database
cost, sustained queue growth and rollback checks remain in the
[qualification plan](qualification.md).
