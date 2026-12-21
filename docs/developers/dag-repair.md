# Verify and rebuild a DAG run projection offline

Use this procedure for an unreadable DAG checkpoint or inconsistent node index on a stopped store. Ordinary reads still load the saved checkpoint. They do not automatically replay the stream. The maintenance build folds the retained v1 records through the existing reducer. It never runs a mapper, starts a child or dispatches a business effect.

**Scope** is one store incarnation, schema and run. The only possible writes are the target `dag_runs.checkpoint_payload` and that run's `dag_run_nodes` rows in one transaction. A missing run, untrusted digest, missing event or receipt, altered operational inventory or uncertain external effect requires investigation or full restoration.

## Isolate and establish trust

1. Stop and exclude every writer, delivery worker, callback, operator, observer refresh, retention job and schema changer for the store. Disable automatic restart. Check sessions and outstanding owner grants. Lease expiry alone cannot prove isolation. Keep hosts disconnected throughout verification, repair and readback.
2. Preserve a forensic copy. Restore a **known-good protected backup** to a separate, isolated database of the same provider. Retain the original incarnation and schema contents. Exclude all application access to that restore. Use a separate read-only connection. The backup must already verify at the exact same head, with equivalent operational state outside the projections. A fresh copy of the damaged checkpoint or an older good snapshot cannot establish this.
3. Check the store provenance independently. Record `orcacore_execution_store.incarnation` and the surviving `dag_runs.run_id`, `version` and `checkpoint_sha256` from trusted evidence. Use canonical dashed GUIDs, positive decimal version and 64 lowercase hexadecimal characters. Never reconstruct the digest from the suspect payload or the version from the largest surviving event. Checksums cannot prove provenance if history and anchors changed together.
4. Verify this is projection-only damage. Compare immutable history and receipts, ownership and request state, bindings, child streams, subscriptions, outbox obligations, protected settlements and capacity records. This tool cannot reconstruct lost operational evidence. If a table is missing, the schema differs, or the fault boundary is uncertain, keep the store isolated.
5. Arrange provider access to all required tables and catalog metadata. SQL Server requires database-level `VIEW DEFINITION` for the cross-schema checks. The target connection also needs the write and locking permissions for this operation. Do not disable triggers, policies, constraints or visibility checks to force a result.

## Build and diagnose

From the repository root, choose `PostgreSql` or `SqlServer`. Use the same provider version as the isolated store. The opt-in build is excluded from packaging and publishing. Give it a separate output directory.

```powershell
$provider = 'PostgreSql'
$project = "src/OrcaCore.Providers.$provider"
$artifacts = 'C:/codex_scratch/workflow-orca/maintenance/artifacts'
dotnet build $project -c Release -p:DagMaintenance=true "-p:ArtifactsPath=$artifacts"
if ($LASTEXITCODE -ne 0) { throw 'Maintenance build failed' }
$tool = "$artifacts/bin/OrcaCore.Providers.$provider/release/OrcaCore.Providers.$provider.dll"
if (-not (Test-Path -LiteralPath $tool)) { throw 'Check the provider build output' }
```

Supply `ORCACORE_DAG_CONNECTION_STRING` and `ORCACORE_DAG_BACKUP_CONNECTION_STRING` through the isolated process environment. Keep credentials out of command lines and logs. The commands below are separate operator actions. Retain the exact coordinates, binary identity, backup identifier, time, result and reason for each action.

```powershell
$schema = Read-Host 'Isolated target schema'
$incarnation = Read-Host 'Trusted store incarnation'
$run = Read-Host 'DAG run ID'
$version = Read-Host 'Trusted head version'
$digest = Read-Host 'Trusted checkpoint SHA-256'
$target = @($schema, $incarnation, $run, $version, $digest)
dotnet $tool --dry-run @target
```

A diagnostic dry run checks history, the pinned head and projection fields in a consistent view. Its diagnostic plan is insufficient for apply.

| Exit | Status | Action |
|---|---|---|
| 0 | `Verified` | For a healthy diagnostic, investigate other causes. After repair require verified readback. |
| 1 | `ProjectionMismatch` | Inspect the reason. Only a protected dry run can produce the full repair plan. |
| 2 | `UnverifiableHistory` or `ConflictingEvidence` | Stop. Investigate history, operational evidence, catalog, grant, timeout or backup mismatch. |
| 64 | Usage | Check the argument order, identity formats and environment. |

A missing reply, an unexpected process exit or `commit-unknown` leaves the write outcome uncertain. Follow the recovery procedure below.

## Prepare and explicitly apply

Only after verifying both assertions about quiescence and the limited fault boundary, run the protected comparison. Both flags are operator attestations. They do not shut down other hosts.

```powershell
$backupSchema = Read-Host 'Protected restore schema'
$proof = @('--protected-backup', $backupSchema, '--quiesced', '--projection-only')
dotnet $tool --dry-run @target @proof
```

Review the printed run, status and reason. On a repairable mismatch retain the **128-character** lowercase hexadecimal plan from this protected invocation. It binds the observed damage, target, protected copy and retained evidence. Do not substitute a plan for another run or a changed restore. A healthy protected result needs no write.

```powershell
$plan = Read-Host 'Reviewed protected plan'
if ($plan -cnotmatch '^[0-9a-f]{128}$') { throw 'Invalid protected plan' }
dotnet $tool --apply @target @proof --plan $plan
```

Apply rechecks the store, catalog, history, backup, duties, inventory, grants and plan under locks, replaces only the two projections when necessary and compares the result before committing. An intact result reports `unchanged` on a verified repeat. An original mismatch with different suspect bytes requires fresh investigation.

## Read back or restore

1. Keep isolation. Repeat the **protected dry run**. Require exit 0 and `Verified` for the same head. Compare checkpoint digest and node fields with the trusted copy. Check the nonprojection inventory and verify no grants, obligations, events or receipts were invented.
2. If the apply reply was lost, inspect the authoritative store first. A verified result needs no further mutation. For the unchanged original mismatch, revalidate the protected plan and repeat only that exact apply. If verification or inventory diverges, stop. Never manually advance the version or settle a claim to bypass a refusal.
3. For wider damage, preserve the failed copy and restore the approved consistent database and associated operational evidence into a new isolated environment. Verify it before cutover. Reconcile effects that could have occurred after the backup, fence old writers, and follow the provider's restore and incarnation procedure. Replaying projections alone cannot recover those effects.
4. Before reconnecting workers, verify the isolation boundary and expected pending duties. Resume one eligible host, then verify original child IDs, joins, cancellation and receipts against the plan. A previously pending delivery may now run. A completed child must not start again. Restore other workers and retention only after the checks pass.

## Limits and evidence

- Verification admits at most 100,000 versions and 128 MiB of measured history. SQL reads pages of 128 and checks additional receipt, projection and operational inventories. The inventory includes unrelated provider rows, so an otherwise small run can be refused on a busy store.
- SQL uses a 5-second lock timeout and a 10-second cancellation budget. Protected comparison and apply take store-wide table locks on the target. Database cancellation and rollback can outlast a requested deadline. Do not weaken isolation or split replacement into several commits to fit the window.
- These limits measure rows and encoded bytes. Heap allocation and peak working set can exceed the encoded size. One 99,999-node development repair used 9.20 seconds of the 10-second budget and the test host peaked at 2,403 MiB. The separate 99,999-record measurement covers the fold only. Test the same engine, provider and data shape in isolation before scheduling downtime.
- InMemory is a same-process development harness. It requires a separately captured immutable image of the original live store before damage. It compares under the store gate and swaps a detached snapshot and checkpoint together. There is no external attach or recovery after process loss. A missing image or unresolved protected child evidence blocks the swap.

## Check the source build

Run the following commands separately from ordinary shipping builds. The SQL tests use disposable Docker containers.

```powershell
$checks = 'C:/codex_scratch/workflow-orca/maintenance/checks'
dotnet test tests/OrcaCore.ProviderCertification -c Release -p:DagMaintenance=true "-p:ArtifactsPath=$checks" --filter 'FullyQualifiedName~DagHistoryTests'
foreach ($provider in 'PostgreSql', 'SqlServer') {
    dotnet test "tests/OrcaCore.Providers.$provider.Tests" -c Release -p:DagMaintenance=true "-p:ArtifactsPath=$checks" --filter 'FullyQualifiedName~DagRunSqlVerificationTests'
}
```

At the offline recovery checkpoint, the InMemory suite passed 36 cases. Both SQL providers passed the history checks and ten repair cases each, including a populated unexpected column on either projection table. The latter tests were added after review identified that a node replacement could otherwise discard an unknown value. Restart fixtures cover pending starts, cold waits, unjoined terminal children, cancellation, terminal runs, duplicate delivery and stale ownership. Normal builds omit the maintenance entry point. Ordinary read measurements showed some higher medians and about 1% more allocated bytes on the wide and chain fixtures.

See the [SQL drills](../../openspec/changes/rebuild-dag-run-projections/artifacts/sql-drills.md), [replay measurements](../../openspec/changes/rebuild-dag-run-projections/artifacts/measurements.md) and [verification plan](../../openspec/changes/rebuild-dag-run-projections/artifacts/verification.md). These are source-build checks with disposable stores. Existing provider support levels still apply.
