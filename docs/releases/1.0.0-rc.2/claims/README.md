# RC2 PostgreSQL continuation claim rebuild

**Unpublished.** [The previous candidate](../continuations/README.md) passed
both reference endurance runs but missed retry deadlines under 16 concurrent
invoices. The [load driver](https://github.com/dekrevedko/Workflow-orca/tree/7ef9c7fc8802b05e97c1a8806e88d2eae158ff94/eng/qualification/BusinessWorkflows)
and [failure records](../continuations/load-investigation.json) identify those trials.

A new PostgreSQL regression submitted 101 continuation signals for one
instance and one each for two others. A claim capped at 100 used to omit
both other instances. The provider now ranks eligible signals per instance,
giving each instance a turn before duplicates. The live-worker exclusion,
claim count, five-second step timeout and original workflow inputs remain
unchanged. In focused source replays Durable and DAG each finished three
32-invoice stages at concurrency 16, then 32 serial invoices and a ledger
check. Those replays used project references.

## Hosted archive

[Build identity](build.json) and [checksums](SHA256SUMS) pin the twelve
packages from [hosted CI](https://github.com/dekrevedko/Workflow-orca/actions/runs/50384548321).
The [test reports](trx.json) record 3,186 passes, eight unexecuted tests
and zero failures. [Six native profiles](native.json) on Windows and Ubuntu
ran 392 cases. [Engine verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/50384553619)
and [Lean DAG verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/50384558454)
passed. Only the hosted archive is eligible for the following trials.
Local builds produced different package and DLL hashes.

## Invoice concurrency and recovery

[Audited profiles](load-profile.json) include the measured concurrency, elapsed
time, p50, p95, maximum latency and recovery ratios. The engines ran separately
on one Windows host. Each column shows **completed invoices per second / p95
seconds**. A slot was refilled when an invoice completed. Each stage drained
before the next one started. All requested concurrency levels were reached.

| Engine | 1 | 2 | 4 | 8 | 16 | Back to 1 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Ephemeral | 9.36 / 0.141 | 18.89 / 0.141 | 36.89 / 0.142 | 71.45 / 0.149 | 131.64 / 0.158 | 9.49 / 0.141 |
| Durable | 0.093 / 11.02 | 0.178 / 12.02 | 0.348 / 13.02 | 0.616 / 15.00 | 0.696 / 25.00 | 0.091 / 12.01 |
| DAG | 0.055 / 19.07 | 0.104 / 21.00 | 0.200 / 21.01 | 0.385 / 23.00 | 0.525 / 32.99 | 0.055 / 19.00 |

Four warmup invoices preceded six measured stages of 256 invoices for
Ephemeral and 32 each for Durable and DAG. Each group of four had a retried
match, two disputed invoices and one hold. All 1,932 invoices including warmup
reconciled with 483 expected retries and 392 unique posting receipts. The
checker rejected 78 deliberately altered ledgers.

From 8 to 16, Durable gained 13% throughput while p95 rose 67%. DAG gained
36% throughput while p95 rose 43%. Serial throughput returned within 2% of
baseline for all three engines. Ephemeral was still scaling at 16. Work
differs across engines. These small closed-loop samples describe this host
and workload, with no fixed arrival-rate guarantee. The separate reference
workloads retain their own release thresholds.

## Operational evidence

The [hosted PostgreSQL jobs](https://github.com/dekrevedko/Workflow-orca/actions/runs/50391170887)
passed all six repetitions. The continuous hour measured 5,424 workflows on
Windows and 6,336 on Ubuntu. The [value and restart probes](value-probes.json)
also passed against the hosted packages.

The [first worker-loss series](handoff.json) stopped on trial nine. The
surviving worker completed the original run, but the next queued child did
not reach its protected wait within the pilot deadline. Two diagnostic
series of 35 and 100 trials and a fresh standard series of 20 all passed.
There is no causal diagnosis from the first failure. The failed trial
remains part of the release decision.

## Reference endurance

Both [reference campaigns](qualification.json) passed all original thresholds.
[Ephemeral](ephemeral.json) completed 511,920 workflows over 10,665 windows.
[PostgreSQL](sustained.jsonl) completed 48,864 measured workflows in 1,018
windows. The minimum rate was 0.648 workflows/s, with maximum DAG and ordinary
window p95 of 18.61 and 9.07 seconds respectively. Restore through drain took
46.98 seconds and left no reservations, queued requests, backlog or active work.
See the [hosted repetitions](postgresql.json), [short runs](short.jsonl),
[worker rerun](worker-loss.jsonl), [operator](operator-drills.jsonl) and
[loopback alert receipts](local-alerts.json).

These measurements predate the additional correctness work. The extended
business campaigns and the next reference trials belong to the rebuilt
archive. This build has no release approval.
