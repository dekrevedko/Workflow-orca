# Offline DAG projection drills on PostgreSQL and SQL Server

On 2026-12-21 both providers restored a pre-fault backup into a separate database, verified an exact repair plan, rebuilt a damaged checkpoint and node index, and returned `unchanged` on repeat. Both also refused incomplete history. A second independent restore recovered the original verified image after that refusal. Hosts stayed disconnected. See the [operator procedure](../../../../docs/developers/dag-repair.md) for isolation and cutover requirements.

## Scope and setup

Source was `d6a7e0fb2a38e70a12a5a9c4464699dff18be46d`, Release with `DagMaintenance=true`, .NET SDK 10.0.403 and runtime 10.0.14 on Windows. Docker Engine 29.10.1 ran Linux amd64 databases on loopback. Each provider used its own disposable containers. The two providers ran in parallel.

| Database | Image | Image digest (SHA-256) |
|---|---|---|
| PostgreSQL 17.10 | `postgres:17-alpine` | `dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4` |
| SQL Server 2022 Developer CU25, 16.0.4255.1 | `mcr.microsoft.com/mssql/server:2022-latest` | `e07b9699a2b749969f19d86563ceeea22bd3a69f7f1db85a8d1ac4bdaf0c6f56` |

A temporary console initialized one `drill` schema per fresh database through the registered provider initializer. It seeded committed histories through the normal store ports and disposed the service provider before taking a backup. It ran each maintenance command in a fresh `dotnet` process outside the test runner. No workflow engine or dispatcher ran in these drills. Random IDs and timestamps differed between stores. The two providers used the same fixture recipes.

- Small used [CreationAndReplayAsync](../../../../tests/OrcaCore.ProviderCertification/DagRunCertification.cs). It commits a creation, then retries the same operation.
- Paged used [CreatePagedCancellationAsync](../../../../tests/OrcaCore.ProviderCertification/DagRunCertification.SqlPages.cs). Versions 128 and 129 share the final receipt and cross a page boundary. The run alternates integrity faults and reconciliation before cancellation.
- Wide and deep used the same fixture builder in scratch with `Enumerable.Range(0, count)` and the closing version parameterized. Wide used count 512 and stopped at creation. Deep used count 2 and closed at version 256 followed by the grouped terminal record. Depth here means stream length. The fixtures have no admitted children.

## Commands and controls

The temporary runner referenced the provider projects and the certification fixture project. This lab transcript uses `$lab` for the scratch directory. The `pg` and `ms` runs used separate containers for each pair of fixtures and another pair for the aggregate budget check. The runner and its generated data remain outside the repository.

```powershell
$out = "$lab/out"
dotnet build "$lab/Probe.csproj" -c Release -p:DagMaintenance=true "-p:ArtifactsPath=$out" -m:4
$probe = "$out/bin/Probe/release/Probe.dll"
dotnet $probe pg small paged
dotnet $probe ms small paged
dotnet $probe pg wide deep
dotnet $probe ms wide deep
dotnet $probe pg budget
dotnet $probe ms budget
```

| Executed maintenance DLL | SHA-256 of the local build |
|---|---|
| `OrcaCore.Providers.PostgreSql.dll` | `dae3b938734e4206ba7fbdcce49ba81a2cbc776ef84004d5e5b2588a1aade6cf` |
| `OrcaCore.Providers.SqlServer.dll` | `1668671205bda7ec4ac16f5d276c0c4c4cf87152029a60ca8820295519fb2e98` |

To build the provider tool directly from the repository, set `$provider` to `PostgreSql` or `SqlServer` and choose an isolated output directory. The arguments below reproduce the separate maintenance invocations. Review each result before proceeding, as described in the operator procedure.

```powershell
$project = "src/OrcaCore.Providers.$provider"
dotnet build $project -c Release -p:DagMaintenance=true "-p:ArtifactsPath=$out"
$tool = "$out/bin/OrcaCore.Providers.$provider/release/OrcaCore.Providers.$provider.dll"
$target = @('drill', $incarnation, $runId, $version, $digest)
$proof = @('--protected-backup', 'drill', '--quiesced', '--projection-only')
dotnet $tool --dry-run @target
dotnet $tool --dry-run @target @proof
dotnet $tool --apply @target @proof --plan $plan
```

The runner pinned `incarnation`, `run_id`, `version` and `checkpoint_sha256` from the sole healthy run before damage. It set `ORCACORE_DAG_CONNECTION_STRING` for the isolated target and `ORCACORE_DAG_BACKUP_CONNECTION_STRING` for the independent restore only on protected commands. The 128-character `$plan` came from the damaged protected comparison. The diagnostic returned a 64-character observation. Neither credentials nor input values are needed in the transcript.

### Restore handling

Each shape had its own database, archive and restore. These are the small-run commands with fixed lab database names. For PostgreSQL, `$container` identifies the disposable server. The lab created `evidence_small` empty before restoring. The process checked `SHOW transaction_read_only` on a fresh connection after setting the database default.

```powershell
docker exec $container pg_dump -U postgres -Fc -d sample_small -f /tmp/sample_small.dump
docker exec $container sha256sum /tmp/sample_small.dump
docker exec $container pg_restore -U postgres -e -d evidence_small /tmp/sample_small.dump
```

```sql
ALTER DATABASE evidence_small SET default_transaction_read_only=on
```

SQL Server used separate commands on `master` and checked `sys.databases.is_read_only`. It also hashed the backup file inside the container using `sha256sum`.

```sql
BACKUP DATABASE sample_small TO DISK='/var/opt/mssql/data/sample_small.bak' WITH COPY_ONLY,CHECKSUM
GO
RESTORE VERIFYONLY FROM DISK='/var/opt/mssql/data/sample_small.bak' WITH CHECKSUM
GO
RESTORE DATABASE evidence_small FROM DISK='/var/opt/mssql/data/sample_small.bak' WITH CHECKSUM,RECOVERY,
    MOVE 'sample_small' TO '/var/opt/mssql/data/evidence_small.mdf',
    MOVE 'sample_small_log' TO '/var/opt/mssql/data/evidence_small_log.ldf'
GO
ALTER DATABASE evidence_small SET READ_ONLY
GO
```

The backup archive and each restore were isolated within the same disposable server, with no other application clients. The PostgreSQL read-only default can be overridden by a privileged user. These checks establish restore behavior for the controlled exercise only. Off-site protection, least-privilege deployment and reopening a restored production store require separate qualification.

## Observed costs

The byte counts come from summing the native byte lengths of `dag_run_events.payload` and `dag_run_operations.receipt_payload` and reading `dag_runs.checkpoint_payload` before fault injection. Lengths matched across the two providers. They exclude indexes and unrelated inventory.

| Fixture | Node rows | Versions | Receipts | Record bytes | Receipt bytes | Checkpoint bytes |
|---|---:|---:|---:|---:|---:|---:|
| Small | 2 | 1 | 1 | 1,929 | 252 | 1,712 |
| Wide | 512 | 1 | 1 | 241,312 | 252 | 238,545 |
| Deep | 2 | 257 | 256 | 88,224 | 64,916 | 1,820 |
| Paged | 129 | 129 | 128 | 134,772 | 32,404 | 65,002 |

Times below are milliseconds from one invocation per cell, including process startup, connection and teardown. Healthy is the first unprotected dry run. Prepare is the protected comparison after damage. Repeat uses the same protected apply token. Peak is the highest observed `Process.PeakWorkingSet64` during apply, rounded to MiB. It includes the .NET process and excludes the database. Results vary with cache state, concurrent activity and monitoring overhead.

| Provider | Shape | Healthy | Prepare | Apply | Repeat | Prepare lock | Apply lock | Peak MiB |
|---|---|---:|---:|---:|---:|---:|---:|---:|
| PostgreSQL | Small | 480 | 527 | 560 | 496 | 245–307 | 244–308 | 51.2 |
| PostgreSQL | Wide | 385 | 590 | 1,627 | 621 | 307–369 | 1,315–1,377 | 74.7 |
| PostgreSQL | Deep | 319 | 558 | 682 | 557 | 275–337 | 365–428 | 64.2 |
| PostgreSQL | Paged | 500 | 620 | 1,111 | 640 | 272–336 | 765–828 | 66.7 |
| SQL Server | Small | 875 | 553 | 776 | 671 | 191–296 | 314–429 | 59.4 |
| SQL Server | Wide | 842 | 690 | 1,921 | 701 | 314–433 | 1,545–1,650 | 86.0 |
| SQL Server | Deep | 428 | 600 | 676 | 630 | 237–342 | 313–419 | 75.1 |
| SQL Server | Paged | 474 | 539 | 849 | 542 | 175–279 | 482–588 | 75.2 |

A separate connection polled the target `dag_runs` table for granted `ExclusiveLock` entries in `pg_locks` or granted `OBJECT` mode `X` entries in `sys.dm_tran_locks`. It waited at least 3 ms between samples. The interval runs from the inner span of positive samples to the outer span bracketed by surrounding negative samples. It estimates the period of observed table exclusion, assuming a continuous grant. The catalog filter used the database and object IDs. It did not attribute each observation to a process. The first protected table may lock earlier. Use the complete command time when scheduling isolation.

## Faults and restoration

Every fixture had **one run**. The runner emptied its checkpoint payload using a zero-length binary value and deleted ordinal zero from the node table in the disposable target. This happened after creating the archive and obtaining a healthy protected plan.

| Action | Observed result on both providers |
|---|---|
| Diagnose healthy, then compare with the restored database | Exit 0, `Verified` and `matches` |
| Substitute target for the protected copy or an all-zero digest for the trusted digest | Exit 2, respectively `same-store` and `untrusted-head` |
| Diagnose damaged state and prepare with the protected copy | Exit 1, `ProjectionMismatch` and `checkpoint-and-nodes` |
| Submit the pre-damage protected plan after damage | Exit 2, `stale-plan` |
| Apply the damaged protected plan and immediately repeat | Exit 0, `repaired` then `unchanged`, both returning the supplied token |
| Repeat both healthy comparisons after repair | Original diagnostic observation and original protected inventory plan matched exactly |

### Small-run fault injection

1. A separate uncommitted `UPDATE drill.dag_run_nodes SET node_id=node_id` held a conflicting lock. The 5-second lock timeout stopped apply after 5,285 ms on PostgreSQL and 5,317 ms on SQL Server. The blocker rolled back.
2. With ordinal zero already missing, the fixture added `CHECK (ordinal>0)` to the node table to force failure during insertion after the payload update and node deletion. Both tools returned exit 2, `maintenance-aborted`. After removing that temporary constraint the observation and full damaged plan were identical to the pre-attempt values. The original apply then succeeded. This was a database error inside a real transaction.
3. After successful verification the runner deliberately deleted version one. Apply returned exit 2, `incomplete-history`. The archive hash still matched its initial value. The runner repeated the restore commands with `fallback_small` as the new destination, including separate SQL Server files. It left the failed target alone. With the fallback database as the target and `evidence_small` as the protected copy, the diagnostic matched the original 64-character observation, and the protected comparison reported `Verified`. No hosts attached.

| Provider | Small archive SHA-256 | Backup and hash, ms | Evidence restore, ms | Fallback restore, ms |
|---|---|---:|---:|---:|
| PostgreSQL | `1a791189a139d693ef058d00bf5e1e187f697a51071f118db467aaf2f9dd93e4` | 451 | 3,096 | 2,275 |
| SQL Server | `5385b2419b511a44b8f9b0f1c1765d986f9848a477f3fec0620e82a157bdac31` | 1,889 | 3,070 | 2,347 |

Restore times include setting and checking the read-only state. The SQL Server backup time includes `RESTORE VERIFYONLY`. The disposable databases and backup files were discarded with their containers.

### Budget checks

After the wide repair the fixture replaced only the checkpoint payload with 134,217,729 bytes. A standalone diagnostic and an apply with the prior token each returned exit 2, `verification-limit`. A direct length check confirmed the oversized payload remained intact. The diagnostic process peaked at 40.8 MiB on PostgreSQL and 48.3 MiB on SQL Server. These measurements cover preflight refusal. Allocation for a valid 128 MiB history remains unmeasured here.

A separate small store had three concurrent uncommitted updates, one each on `dag_run_events`, `dag_run_nodes` and `dag_run_operations`. The runner released the first two by rolling back at approximately 3.5 and 7 seconds after starting apply. The third remained held. The overall 10-second cancellation budget stopped apply before another 5-second lock wait could complete. PostgreSQL returned `maintenance-aborted` after 10,111 ms and SQL Server after 10,089 ms. After releasing the third blocker both comparisons exactly reproduced the original damaged plans. Apply and repeat then succeeded.

These are single-machine observations on synthetic stores. They do not establish maximum safe sizes, throughput, a production outage budget or an endurance qualification. The SQL Server provider remains experimental. Operational inventory includes unrelated provider rows and can dominate lock time on a larger database. See the [verification plan](verification.md) for separate child restart and effect checks.
