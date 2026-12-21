# Verification plan for continuation scheduling

## Evidence motivating the change

Exploratory Release probes on e3cbc598, .NET 10.0.403 and disposable PostgreSQL 17 with five logical processors. A delayed workflow blocked inside one body. A second lookup threw once and had a 40 ms retry or an initial delay followed by a zero-backoff retry. Four contested trials held the blocker for 11.5 s. Add a control and six concurrent instances with an eligible second host. Count each instance once. Require expected output, body entries on attempts 1 and 2 of the same operation, one terminal fact and one blocker entry.

| Variant | Passed | First 5 s case | Zero backoff |
|---|---:|---:|---:|
| Current scheduling | 8/11 | 8,809 ms | One body entry |
| One additional recovery drive | 11/11 | 3,843 ms | 8,734 ms |
| Common bounded decision | 11/11 | 3,864 ms | 3,791 ms |
| Refill alone | 11/11 | 894 ms | 1,744 ms |
| Common policy and refill | 11/11 | 901 ms | 814 ms |
| Both with a local wake | 11/11 | 904 ms | 831 ms |
| Full execution-state replay alone | 9/11 | 8,748 ms | 11,374 ms |

These individual observations measure timer due to second physical entry. In the zero-backoff case that timer precedes the first attempt. A step deadline uses its own admission coordinate. Do not infer a deadline violation from the table alone. Under 2.7 s polling, hints shortened the observed interval from 1,995–2,145 ms to 775–998 ms. Dropped and duplicated hints each passed two cases under normal polling. This supports advisory wakes. These are neither release limits nor proof for an implementation.

The combined prototype also passed 24 selected integration cases and six unpaced [invoice sample](https://github.com/dekrevedko/Workflow-orca/tree/76fa666dd80801afac6cfce0fce7ffb1ebf63988/samples/OrcaCore.BusinessWorkflows) batches. It used a required event-writer registration and allowed two existing nullable warnings, preserving pacing, steps, deadlines and limits. All 24 invoices completed with zero reserved and queued capacity. Treat this as exploratory source evidence.

## Required acceptance after adoption

| Case | Distinguishing setup and observations |
|---|---|
| AC-676 | Gate a sibling and leave capacity free. Advance a controlled clock through a due retry. Require physical entry before releasing the gate when eligible. Capture timer fire, commit, claim, admission, deadline, entry and settlement separately. Repeat on the recovery path with the normal claim held and without a new event. |
| AC-676 | Repeat zero and delayed backoff with cancellation, deadline, incompatible definition, ownership loss and interrupted commit at each handoff. A stale local attempt must not enter after a prior winning control. Check unchanged attempt coordinates on recovery, result fencing and no repeated effects from mere conflict. |
| AC-677 | Compare one and multiple slots. Force inline and recovered inner loops through yields, policy boundaries and rollover. Charge each fresh segment and combine a pending dispatch with an exhausted budget. Require turn release, peer progress and a surviving admission before a new fair turn. Pin a hot key with repeated wakes, visit other keys and alternate recovery with ordinary work. Track reservations, active tasks and unresolved claims. Assert bounded totals and progress after capacity returns. Exercise claim failures, poison, cleanup exceptions, renewal, partial batches, shutdown and uncooperative returns. |
| AC-678 | Disable hints, reorder and duplicate them and flood a full channel. Verify commit-before-notify, no signal on abort, independent polling and discovery and no spin during backoff. With a healthy owner, fail any extra body entry caused solely by duplicate signals or claims, even if output matches. |
| AC-678 | Use compatible and incompatible workers sharing only storage. Move a cold wait between hosts, repeat with an unresponsive owner, then restore the old worker. Assert the predecessor cannot advance, renew or settle a successor. Exercise callback-only ingress and remote control without a business executor. |

For AC-678 inject loss after possible entry but before outcome commit. Exercise authorized and forbidden recovery separately. A permitted redispatch uses a fresh physical identity and the original operation, ordinal, attempt deadline and retry budget. Assert one winning commit on completion and no entry past the deadline or a winning control. For protected work test missing proof, exact prior return and trusted death proof, preserving outstanding effects. A committed policy retry instead advances the ordinal once with a deadline based on admission of the new attempt.

Run deterministic schedules against InMemory in process and PostgreSQL and SQL Server on real storage. Exercise independent relational processes, rollback to the prior binary, actual provider time, hosted shutdown and mixed worker capabilities. Preserve the same admission limits. Run Ephemeral ownership and DAG child, join and cancellation controls. Check claims per completion, CPU, peak pending keys, peak reservations, queue age, fairness and p50/p95 entry latency under fixed workloads and an outage.

Repeat the historical unpaced workload and record both successful and failed physical attempts. Keep [#76](https://github.com/dekrevedko/Workflow-orca/issues/76) open pending its exact-candidate conditions. For [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) separate the known unproven-rollback stall from attested rollback and verified stop. The latter two drained 64/64 in the experiment. Never weaken quarantine to make a scheduler test pass. Reserve the 12-hour campaign for release-candidate qualification.
