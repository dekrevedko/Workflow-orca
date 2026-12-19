# RC2 continuation and recovery rebuild

**Unpublished. Held after the concurrency test.** This record identifies one candidate only. The [earlier archive](../recovery/README.md)
passed its reference workloads and then exposed two additional invoice failures.
Keep each archive's results with its own manifest.

## Package identity

The [hosted build](https://github.com/dekrevedko/Workflow-orca/actions/runs/50218379600)
used source `d32820813b2adf1eaa140938d0fd5164adc19a3f`. Verify the archive
against [build.json](build.json) and all 12 packages against [SHA256SUMS](SHA256SUMS).
The [test reports](trx.json) record 3,185 passed, eight unexecuted and zero failed.
[Six native profiles](native.json) ran 392 cases on Windows and Ubuntu. The
trimmed and AOT logs repeat IL2026 and IL3050 for two handwritten metadata
construction calls in the negative consumer fixture. The fixture demonstrates
a renamed JSON property, rejects that context, then exercises a supported one.
[Engine verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/50218383653)
and [Lean DAG validation](https://github.com/dekrevedko/Workflow-orca/actions/runs/50218387415)
passed on this revision.

## Reproduction and resolution

| Investigation | Failure evidence | Candidate change |
| --- | --- | --- |
| [#76](https://github.com/dekrevedko/Workflow-orca/issues/76) | [Invoice 21 timed out](retry-investigation.json) while other instances kept a batch busy. | Shared turns yield after at most 32 commands or one second of admissions. Stricter configured limits still apply. |
| [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) | [Two workers](ledger-investigation.json) exhausted both ledger slots. Even after grouping claims, 176 completed invoices left one quarantined slot. | PostgreSQL groups live continuation claims by instance. A protected admission at a segment boundary receives one fresh, single-command dispatch segment on the admitting host. The normal witness, lease and version checks still apply. |
| [#78](https://github.com/dekrevedko/Workflow-orca/issues/78) | Two lone surrogate halves and U+FFFD returned the same instance on the intermediate archive. | Reject malformed UTF-16 before encoding values and before binding workflow start keys. Preserve valid replacements, pairs and existing stored data. |
| [#79](https://github.com/dekrevedko/Workflow-orca/issues/79) | Five oversize positions threw after acceptance. On host restart the state-growing step ran seven times across two workflows. | Park on SFE-LIMIT-010 at the observed stream version. Preserve the latest checkpoint, expose the accepted handle and allow cancellation. |

The short source replay for #77 completed 106 batches (424 invoices) with two
hosts and an empty ledger after every batch. The delayed line-item diagnostic
on the earlier archive changes the workload and earns no original DAG credit.

## Value and restart probes

[Four fresh consumers](value-probes.json) of this feed verified [the migration examples](../../../migration-to-1.0.md).
Both metadata modes rejected malformed strings, nested values and map keys.
Reflection rejected an omitted zero and wrote nine. Generated metadata rejected
the shape with SFE-TYPE-002. Literal U+FFFD acquired its own binding and a different
valid input conflicted. The PostgreSQL replay of five envelope limits produced
one park per workflow, zero retries, two retained checkpoints, two state-growth
calls in total and five successful cancellations after host replacement.
A Pacific writer and Pacific reader agreed on three PostgreSQL checkpoints.
A UTC reader rejected the local timestamp and reproduced UTC and explicit
offset values. These checks use separate processes and disposable infrastructure.

## Reference qualification

[Hosted PostgreSQL](postgresql.json) passed on both platforms. The local
[short runs](short.jsonl), [worker loss](worker-loss.jsonl), [operator drills](operator-drills.jsonl)
and [loopback alerts](local-alerts.json) passed. Deployment access and real
alert routing remain environment-specific.

Both [twelve-hour reference runs](qualification.json) passed at the original limits.
[Ephemeral](ephemeral.json) finished 512,016 workflows and cancelled 42,668 waits.
[PostgreSQL](sustained.jsonl) completed 47,952 measured workflows in 999 windows.
The slowest window delivered 0.661 workflows/s. Maximum ordinary and DAG window
p95 were 7.70 and 23.50 seconds. Four-job restore through drain took 42.21
seconds and left no active instances, DAGs, reservations or queued work.

## Concurrency investigation

The [separate invoice load test](load-investigation.json) used a closed-loop
client. Each run had four warmup invoices. Each measured stage mixed matches,
price disputes, quantity disputes and holds. Ephemeral used 256 invoices per
stage, the database engines 32 each. The first Durable trial ran a serial
stage longer than the accounting workflow's five-minute wait. The corrected
driver deferred accounting until after measurement. Workflow deadlines stayed
unchanged.

| Engine | 1 in flight | 2 | 4 | 8 | 16 | Return to 1 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Ephemeral, invoices/s | 9.40 | 19.00 | 37.49 | 71.30 | 142.18 | 9.51 |
| Durable, invoices/s | 0.093 | 0.179 | 0.348 | 0.582 | Failed | Unreached |
| DAG, invoices/s | 0.054 | 0.104 | 0.203 | 0.372 | Failed | Unreached |

At 16 in flight, Durable failed invoice 149 and DAG failed invoice 161. The
client cancelled outstanding requests. Diagnostic replays began with four
invoices numbered 129 through 132, then admitted 16 concurrently. Both
reproduced the same failed IDs and exposed WF-STEP-TIMEOUT on the second
lookup attempt. From retry eligibility to resumption took 11.773 seconds
and 5.098 seconds respectively, beyond the five-second budget. Keep
[#76](https://github.com/dekrevedko/Workflow-orca/issues/76) open. No
extended twelve-hour pass is claimed here.

The [two-host variant](two-host.patch) applies to the [original examples](https://github.com/dekrevedko/Workflow-orca/tree/76fa666dd80801afac6cfce0fce7ffb1ebf63988).
It shares one DAG definition and receipt sink between two hosts in one
process and checks ledger release after every batch.
