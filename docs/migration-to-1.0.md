# Moving from a preview to the 1.0 line

`1.0.0-rc.1` is published as a prerelease; stable `1.0.0` remains pending. The initial RC1 policy uses a fresh PostgreSQL schema and a fenced cutover. No automatic preview-store migration, mixed-version writer compatibility, cross-version restore or rollback of new-format data to an old reader is qualified.

1. Inventory the current package versions, database, workflow and DAG definition IDs and versions, accepted inputs and external effects. Keep the exact old artifacts and definitions needed to operate the old store.
2. Stop ingress, fence and stop all old writers, and preserve and verify a backup and its cut. Preserve the old store for rollback. Do not let old and new writers share the same state during cutover.
3. Provision a fresh schema for RC1 and deploy the same `1.0.0-rc.1` package version across the selected OrcaCore closure. Retain definition versions needed by any supported nonterminal work. Reconcile the interval after the backup cut before reopening ingress.
4. Exercise access controls, alert delivery, backup/restore, failure recovery and any managed failover in the actual environment before relying on it. The local drills are bounded reference evidence.
5. Roll back only to the fenced old store using its matching old packages and definitions. Reconcile new admissions and effects before switching. Restoring the new store into an older version is not a qualified rollback path.

The optimized RC1 PostgreSQL provider can write shared governance rows that the earlier unpublished RC1 builds cannot read. Do not roll back an optimized store to either of those builds. For the full cutover policy and evidence, see the [acceptance checklist](v1-acceptance-checklist.md#initial-postgresql-cutover-policy), [RC1 operations](releases/1.0.0-rc.1/operations.md#what-changed) and [compatibility](releases/1.0.0-rc.1/compatibility.md).

## Check workflow values before migrating

### Preserve text and start identity

Supply well-formed UTF-16 for workflow values, map keys and start keys. A surrogate
pair represents one Unicode scalar. A lone surrogate is rejected before a new
start can reserve its key. A literal U+FFFD remains valid. Older encoders could
replace malformed input with that character. The stored bytes cannot tell the two
origins apart. Reconcile any suspect request against its original source before
retrying. Keep existing keys and records intact.

### Choose a portable timestamp

Use UTC `DateTime` for an instant, or `DateTimeOffset` to preserve an explicit offset.
A local `DateTime` writes the offset in effect on the writer. A reader in another
zone converts the instant to its own local time. If encoding that value again
changes the bytes, verification fails. For example, noon at UTC−08:00 becomes
20:00 UTC. The two spellings identify the same instant but have different bytes.
Keep matching zone rules on workers recovering existing local checkpoints. Test
replay before moving a workload. Store a zone ID separately for calendar rules.

### Make conditional JSON members explicit

Consider a workflow value declared like this.

```csharp
public sealed class Order
{
    [System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int Count { get; init; } = 42;
}
```

| Input | Reflection metadata | Generated metadata on .NET 10 |
| --- | --- | --- |
| `Count = 0` | Omits the field. Reading it back produces 42, so serialization fails the round-trip check. | Build rejects the reachable conditional member with `SFE-TYPE-002`. |
| `Count = 9` | Writes and restores 9. | The same declaration fails at build, before an input is supplied. |

Remove the conditional ignore attribute and persist `Count` explicitly. Include the
type in the generated context before first workflow use. Missing metadata is a
separate error, `SFE-TYPE-003`. Exercise zero, a nonzero value and omitted legacy
data before cutover. See [the metadata contract](specs/17-selected-mode-capability-matrix.md#codec-and-qualification-boundary).

## Recover an accepted start at the durable envelope limit

A durable start commits its binding before the first foreground drive. In the RC2
rebuild, a checkpoint exceeding the 4 MiB serialized envelope limit parks the
instance at the last committed position. `StartOrGetAsync` returns its accepted
handle. The snapshot reports `Waiting` with failure code `SFE-LIMIT-010`. No business
outcome was produced. The first checkpoint may be absent. Later failures preserve
the previous checkpoint, including any record that a step was admitted.

1. Keep the original key, input and definition version. A changed input conflicts.
   On older builds where the foreground call threw, look up the binding with
   `IWorkflowStartIdempotencyStore.GetStartedAsync(key.Value, token)`. When present,
   pass its instance ID to the registered definition handle's `GetInstanceAsync`.
   A missing response alone does not prove the start was rejected.
2. Check the snapshot, checkpoint and external effects. A step may have performed
   work before its result exceeded the limit. A retry under a new key can duplicate it.
3. Request cancellation through the recovered handle and observe the terminal
   status. Durable handles do not provide physical settlement. Reconcile outstanding
   leases and confirm external work has stopped before releasing protected capacity.
4. Bound state growth or store large content externally and carry a durable reference.
   Start replacement work only after reconciling the prior instance. Preserve the
   original binding and its history.

## Issue #16 settlement and failure diagnostics

The preview.3 note in [Matrix 17](specs/17-selected-mode-capability-matrix.md) describes that historical checkpoint.

**Current source.** [WorkflowInstanceHandle](../src/OrcaCore.Abstractions/Facades/WorkflowFacadeContracts.cs)
exposes `WaitForSettlementAsync`. Logical completion can precede the physical return of
ephemeral work. Await settlement before releasing a resource that work may still use.
A handle without a settlement task, including a durable handle, reports `NotSupportedException`.
See the [resource-release recipe](ephemeral-engine-developer-guide.md#issue-16-resource-release-recipe).

**Package evidence.** The [optimized RC1 archive](releases/1.0.0-rc.1/README.md#optimized-rc1)
contains the method in `OrcaCore.dll`. This verifies API presence for that archive.
Use the settlement recipe to validate the behavior of each deployed engine.

## Current durable DAG run contract

[Task 1.1 RC-3](../openspec/changes/admit-durable-dag-run-progression/artifacts/task-1-1-run-contract-rc-3-remediation-2026-10-05.md) governs run progression. These are design revisions, independent of package version numbers.
The [coordinator](../src/OrcaCore.Dag.Hosting/DagCoordinator.cs) and
[durable bridge](../src/OrcaCore.Durable.Hosting/Dag/DurableDagRunBridge.cs) implement the run boundary.
`MaxConcurrentNodes` bounds concurrent child admissions per run. It does not impose a host-wide ceiling.
Check the [acceptance checklist](v1-acceptance-checklist.md) for release qualification.

## Historical rationale for DAG run progression

The [original matrix record](specs/17-selected-mode-capability-matrix.md#approved-durable-dag-run-contract-source-pending-2026-10-05) preserves the rejected RC-1 and RC-2 designs and the original approval of RC-3.
Its source status describes the October 2026 checkpoint.
