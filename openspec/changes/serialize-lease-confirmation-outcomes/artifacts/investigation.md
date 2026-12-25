# Investigation and integration boundary

Master `819ba150` is the comparison point. The [integration retry](https://github.com/dekrevedko/Workflow-orca/actions/runs/51625183998/job/159598128921) reported `TokenNotFound`. The [earlier PR job](https://github.com/dekrevedko/Workflow-orca/actions/runs/51538386355/job/159281087566) reported exhausted confirmation retries. We isolated two distinct intervals.

## Before the provider accepts confirmation

The confirming worker reads a detached quarantined grant at workflow version V. Parent progress commits V+1 or later carrying the same quarantine. On master, [ReadDetachedAsync](../../../../src/OrcaCore.Durable.Hosting/ResourceLeases/SerializedResourceGovernanceAggregate.Disposition.cs) sees a different protected head and returns no match. [ConfirmAndReleaseAsync](../../../../src/OrcaCore.Durable.Hosting/ResourceLeases/SerializedResourceGovernanceAggregate.cs) maps that result to `TokenNotFound`. The original tickets can still be present.

In a clean export of master we applied just the Stage 2 certification schedule from `d0718e29`. We then repeated it with only the two production changes from that commit. No Stage 2 runtime changes are included in this proposal.

| Controlled case | Master | With Stage 2 correction |
|---|---|---|
| InMemory, parent advances from 8 to 13 | TokenNotFound | Passed |
| PostgreSQL, same cut | TokenNotFound | Passed |
| SQL Server, same cut | TokenNotFound | Passed |
| PostgreSQL, actual 64-posting four-wave recovery, 12 to 14 | TokenNotFound | Passed |

For the four-wave test, pause after committing the first nonterminal quarantine. Let the trusted caller capture the original checkpoint. Resume the parent and observe a strictly newer checkpoint before checking the protected head. Both runs hit the same 12 to 14 transition. Keep the original settlement, ticket, receipt, balance and output assertions. This is a sufficient cause. The original CI trace did not capture the ordering.

The Stage 2 branch reloads the whole governance decision on a strictly newer protected head under its existing bounded conflict policy. Same-version digest mismatch and pending or incomplete evidence remain fail-closed. An unqualified retry of every `TokenNotFound` would erase that distinction.

## After the provider accepts confirmation

Pause the existing owner after it commits a suspended workflow with a quarantined token. Confirm while keeping the owner active. In the [current recovery service](../../../../src/OrcaCore.Engine.Durable/Driver/DurableResourceLeaseRecovery.cs) all eight attempts to append the release hit the same grant at version 24. Reserved units were already zero while the checkpoint remained quarantined. Releasing the owner allowed autonomous repair before replay. The [owner acquisition path](../../../../src/OrcaCore.Engine.Durable/Execution/DurableCommandRuntime.cs) correctly excluded a second writer.

In the isolated PR investigation we used the parallel protected composition case with confirmation before admission and no cancellation. Each provider reproduced the exception in three of three gated runs. In three further runs per provider, a prototype returned the committed outcome upon verifying pending repair with a current owner. The first call returned `Released`, replay returned `AlreadyConfirmed` before the owner yielded, then the recorded ID matched and the workflow completed. The prototype sampled current ownership after a conflict. Production needs the stronger typed classification and transfer checks in [the design](../design.md).

## Independent test setup corrections

Commit `43db0c99` uses bounded observation for #86, #129 and the shipment signature example. #133 now waits for a queued obligation and both pool queues before the original deadline interleaving. The first attempted guard still allowed `PendingCommit`. Requiring the queued status passed three forced handoffs. All four tests passed both normally and with the initial worker holding ownership. The assertions on exact correlation, deadlines, delivery, queue counts, cancellation and recovery remain in place.

## Integration ownership

The local branch `codex/stage2-resource-review` at `14827d20` owns the pre-release fix `d0718e29`, the parent-advance test and associated R06 verification. Coordinate delivery there. This change owns post-release caller semantics and separate tests. Stage 2 had no changes in the four test files or the recovery service at review time.

After combining the branches, reconcile the AC-699 and AC-700 identifier collision with #144. Recompute affected R04–R07 inputs, qualification script pins, package provenance and guard inventories from the combined sources. Rerun both confirmation schedules on each provider and the #77 positive and negative controls. No claim of combined qualification, issue closure or historical CI attribution follows from these experiments.
