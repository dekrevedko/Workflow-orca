# RC2 continuation and recovery rebuild

**Unpublished.** This record identifies one candidate only. The [earlier archive](../recovery/README.md)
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

Fresh consumers of this feed verified [the migration examples](../../../migration-to-1.0.md).
Both metadata modes rejected malformed strings, nested values and map keys.
Reflection rejected an omitted zero and wrote nine. Generated metadata rejected
the shape with SFE-TYPE-002. Literal U+FFFD acquired its own binding and a different
valid input conflicted. The PostgreSQL replay of five envelope limits produced
one park per workflow, zero retries, two retained checkpoints, two state-growth
calls in total and five successful cancellations after host replacement.
A Pacific writer and Pacific reader agreed on three PostgreSQL checkpoints.
A UTC reader rejected the local timestamp and reproduced UTC and explicit
offset values. These checks use separate processes and disposable infrastructure.

## Remaining qualification

Hosted PostgreSQL, local operations, the two twelve-hour reference workloads
and the extended workflows must all be evaluated on this archive before promotion.
