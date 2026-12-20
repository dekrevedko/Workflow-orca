# Completion of the execution owner change

This record supersedes the open work in the [earlier implementation record](implementation-evidence.md). The production revision is `1603a4e3cf7023b6ece0745f4943610f9cd9dd5a`, based on PR #74. Its Git tree for `src` is `22b3ba4ff883776d0c47919e19b12d6cd1fd4ac5`. Subsequent commits change qualification, tests, CI and documentation. [Run receipts](completion.json) record exact counts and SHA-256 values. The suites overlap. Adding their totals would double-count scenarios.

## What changed

Each instance serializes authoritative turns. A logical owner can move between threads. A protected call that outlives its authorization can still run physically, but it cannot publish a new result or free a successor’s reservation. Durable admission and commit validate the current store incarnation, owner epoch and persisted decision. Without a trustworthy return or external proof, a slot can remain quarantined. Callers still need idempotent external operations and recovery policies.

| Task | Evidence and limits |
|---|---|
| 5.3 and 6.1 | [Process fault schedules](process-matrix.md). Separate processes exercise live control, loss, pause, takeover, same-version stale work, duplicate delivery and publication boundaries. Both database suites include all 21 owner cuts per provider. |
| 5.4 | [Governance schedules](governance-matrix.md). Ordered promotion, cancellation, timeout, resize, protected ambiguity, receipt identity and parent visibility. |
| 5.5 | [Writer audit](writer-audit.md) and [independent Durable review](final-reviews.md). The review led to fixes for authority bypasses in projections, maintenance, batch commits and protected queue progression. The [Ephemeral and SQL Server review](sqlserver-review.md) records independent scope and the remaining contention limit. |
| 6.2 | The combined checks below include the negative controls and the observed limitations. A completed qualification task records the results of running these checks. It does not certify every platform or interleaving. |
| 6.3 | [Workload results](workloads.md) and [pressure observations](ownership-probes.json). Three unpaced paths, a single validated package feed, three process losses and an operator drill. |
| 6.4 | [Operations and cutover](ownership-operations.md). Isolated PostgreSQL writer exclusion, rollback before new admissions and restoration with a fresh incarnation. Live deployment approval remains separate. |

## Combined checks

A Release solution build with warnings as errors passed. The final local runs used the SDK pinned to 10.0.403. The product code is common to these checks except where an earlier provider or model revision is identified.

| Suite | Result |
|---|---|
| Core, Durable, Ephemeral, acceptance | 424, 346, 721 and 44 passed respectively. |
| Integration | All 141 passed. [Restored tests](restored-tests.md) link the 65 issues, the two multi-host scenarios, #136 and the original #76 and #77 workloads. |
| InMemory provider certification | 361 ordinary cases plus two separate opt-ins for the old reader/writer and concurrent resize. The old hosting binary came from `7f4363730b86954f3a40f0dc6701cb4ca341ddd2`. |
| Hosting | 177 exact ordinary rows. All 58 opt-in controller rows passed in 2,504 seconds. Worker methods run as children of those controllers. |
| SQL Server | All 431 ordinary rows passed together on the final product. The explicit 36-request burst passed in the [52-case SQL run](sqlserver-review.md). A heavier trial of the same optimization hit an application lock timeout. SQL Server remains experimental. |
| PostgreSQL | All 424 ordinary case identities have a pass across runs. The first run passed 418 and failed six because a relocated output missed four legacy JSON inputs and searched for the DAG executable in the checkout. After fixing fixture deployment, a new isolated output passed all six exact identities, with nine neighboring cases also passing. On the final solution build, all nine DAG diamond and legacy JSON rows passed together, including the six original failures. This is a reconciled result across runs. That full run used `c2ee4409`, whose PostgreSQL product code is identical to `1603a4e3`. Later provider fixture changes ran separately. The explicit resize also passed. |
| Public surface and repository | 43 selected repository and contract checks passed, including the declaration inventory. See [CI checks](ci-qualification.md) and [public behavior](surface-review.md) for the exact E07 and D07 inventories, 89 behavior cases, API comparisons, routing and negative controls. |
| Local JIT, trimmed and Native AOT preflight | 84, 56 and 56 cases passed respectively on clean harness `3d1b2f22`. All three verified the candidate package DLLs. The outer host gate rejected this Windows platform as unqualified. No credit for native release certification. |

The 58 explicit cases comprise 24 protected-step recovery, 20 DAG child recovery, eight durable outcome and six lease confirmation cases. Both databases exercised the stopped, fenced and empty lookup histories, delayed submission after return, lost activity with a live late return or a killed worker, and missing obligations on either side of admission. The four #90 integration cases check physical rollback for local and remote cancellation, session loss during execution and actual returned activity before idle session loss. Provider-side activity expiry and stale disposal add to those histories. A lock alone cannot demonstrate physical return.

The [protocol checks](control-review.md) include 3,800 generated histories, 925 strictly controlled paths, 202 native shutdown schedules and their separate negative controls. A further 60 provider property histories exercised append, differential and competing continuations on InMemory, PostgreSQL and SQL Server with two seeds. The 26 TLA+ profiles across seven models produced nine successful property checks and 17 required counterexamples. The controlled full start path encounters unsupported execution context capture. Strict post-commit shutdown remains unqualified. The reviewer reproduced the missing observer wake using `Task.WhenAny` alone and observed all 23 host leases released in the engine trace. The native checks and the narrower strict schedules do not establish the unsupported results.

The [runtime inventories](runtime-inventories.md) preserve the original case identities and historical expectations. Six dedicated runtime jobs passed 328 selected rows, including both bridge cases, and the D04 process job checked eight hard-killed seeds with distinct replacement PIDs. The [recovery controls](mutation-review.md) record provider-clock updates and the independent guards that can mask one-site mutations. All 72 raw stream and delivery recovery checks passed, including 31 on each database. Those checks have a different scope from managed owner exclusion.

## Decision

The task list records local implementation and verification. The change remains active for review. Keep separate the unresolved strict scheduler diagnostics, the host qualification requirement, SQL Server contention, latency and write amplification, and the longer invoice soak. No remote issue closure, rolling upgrade, change in provider support, release or archive follows from these tests.
