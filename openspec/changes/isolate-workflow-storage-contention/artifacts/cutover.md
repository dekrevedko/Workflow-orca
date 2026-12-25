# Offline SQL Server conversion

Use this procedure only for a dedicated SQL Server database created by the supported predecessor. SQL Server remains experimental. PostgreSQL, InMemory and the planned SQLite provider do not use this importer. The converter is a private maintenance build. Ordinary startup cannot migrate data.

## Acceptable input

The only admitted source is the quiesced `045b4caa` layout, protocol 2, with precisely one `001_initial` journal entry. Its SHA-256 is `ef7eaa4f46504502d892b21d9a4cade29f388cbb19f8c50a4e76791a64cb6e54`. Physical catalog fingerprint `acbb3a827a2dfb08719aa838b5d5cd18273a030c5017b7fd19348ac1d67a235b` must also match. A populated store needs the complete format-2 workflow document. A completely unused store may have no documents. The sole governance exception is PR-017's omitted stream version. Keep any unsupported source intact. Never edit a journal, synthesize a workflow document or delete a suspect row to make inspection succeed.

Use three distinct databases on one SQL Server instance, the same dedicated schema name, a controlled administration window and a separate converter credential. This procedure was exercised on SQL Server 2022. Budget for two extra copies, transaction log growth and offline validation of all retained history. The command has a 30-minute cancellation budget. Test the exact data volume before scheduling the outage.

1. Stop admission, workers, callbacks, observers, dispatchers, timers, operators, repair tools and scheduled jobs. Drain DAG leases, queued requests and handles. Reconcile every possible external effect with its authoritative recipient. Preserve protected tickets, recovery evidence and uncompleted duties. An elapsed lease proves nothing about delivery.
2. Inventory **all** access, including privileged operators, proxies and jobs. Disable predecessor logins and end their sessions under the site's operational controls. The converter requires at least one mapped disabled SQL login. It rejects other mapped users, active sessions, user triggers, containment and TRUSTWORTHY. Reserve privileged access for this operation. The converter checks database facts but cannot prove that another administrator will stay out.
3. Set the source to `RESTRICTED_USER` and `READ_ONLY`. Record the independent DAG head inventory, worker-turn ceiling and latest provider time while writes remain fenced. Make a full `COPY_ONLY` backup with `CHECKSUM`. Restore it under a distinct name and distinct files with `CHECKSUM, RECOVERY, RESTRICTED_USER`. Keep that copy read-only and retain the backup and msdb history. Verify a restore independently. The tool checks lineage, identities, disabled users, physical schema, counts, content hashes and identity positions against the frozen source.
4. Provide a new, empty, writable `RESTRICTED_USER` target with no mapped application users or existing user objects. Do not pre-create the application schema. Block normal access to all three endpoints. The tool never changes privileges, switches endpoint routing or terminates sessions.

## Build and inspect

From the reviewed checkout, using PowerShell 7 and the repository SDK, choose a private working directory. Supply `ORCACORE_CUTOVER_CONNECTION_STRING` to this process from the site's secret manager for the isolated administrator (the checks require sysadmin). Never put that value in the manifest, logs or command history. Replace the four example names.

~~~powershell
$work = 'C:\codex_scratch\workflow-orca\conversion'
New-Item -ItemType Directory -Force -Path $work | Out-Null
dotnet build src/OrcaCore.Providers.SqlServer -c Release -p:DagMaintenance=true --artifacts-path "$work\build"
if ($LASTEXITCODE) { throw 'Maintenance build failed' }
$tool = "$work\build\bin\OrcaCore.Providers.SqlServer\release\OrcaCore.Providers.SqlServer.dll"
$draft = dotnet $tool --cutover inspect Legacy FrozenRestore FreshTarget orca
if ($LASTEXITCODE) { throw 'Leave all endpoints isolated' }
[IO.File]::WriteAllText("$work\draft.json", $draft)
~~~

The draft deliberately cannot authorize publication. Keep the returned version, location, backup coordinates and each retirement identity unchanged. Independently prepare and approve a UTF-8 manifest without a BOM. Archive the exact bytes alongside the evidence in immutable storage. Bind all independent evidence to this backup set, LSN, source digest, target and writer inventory.

| Field | Required operator evidence |
| --- | --- |
| `writerInventoryDigest` | SHA-256 of the verified exclusion and writer inventory, including privileged access outside the database checks. |
| `workerHighWater` and `workerHighWaterDigest` | Highest worker turn ever allocated and SHA-256 of independent accounting. The old code calculated new values from retained outbox rows. Their current maximum alone cannot prove this ceiling after removal. If the ceiling is unknown, stop. |
| `trustedDagHeads` and `dagInventoryDigest` | Map every run GUID to its exact positive terminal stream position at the freeze, including runs still active. Supply SHA-256 of the independently retained inventory even when empty. A fresh query of the same damaged source cannot detect a lost suffix. |
| `providerFloor` | Reviewed ISO 8601 UTC instant at least as recent as every retained provider time floor. Do not lower this on clock rollback. |
| `retirement.claims` | For each frozen `kind`, `id` and `identity`, attach the SHA-256 of independent retirement proof as `evidence`. Set `disposition` to `retired` for execution, timer and outbox claims or `safe-to-retry` for a reconciled publication. Include expired and possibly sent attempts. Never certify an ambiguous external effect. |

All digests are nonzero lowercase 64-digit hex. The converter verifies structural checks, coverage, on-store facts and binding to the exact reviewed file. Operators and independent reviewers are responsible for the truth and provenance of external evidence. Store the approved file hash separately. Computing a new hash from an untrusted file at apply time bypasses review.

## Publish and verify

Keep writers fenced throughout. Supply the independently retained reviewed hash in `ORCA_APPROVED_MANIFEST_SHA256`. Record both receipts securely.

~~~powershell
$manifest = "$work\approved.json"
$hash = $env:ORCA_APPROVED_MANIFEST_SHA256
if ((Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hash) { throw 'Review mismatch' }
dotnet $tool --cutover apply $manifest $hash
if ($LASTEXITCODE) { throw 'Resolve with status under exclusion' }
dotnet $tool --cutover status $manifest $hash
if ($LASTEXITCODE) { throw 'Keep all endpoints isolated' }
~~~

Require a published receipt and independently re-opened verified receipt with identical source, new target incarnation, manifest and reconciliation hashes. Creation leaves the target blocked. Copy, replay, proof and publication share a transaction. Retry can reuse a separately reserved worker sequence only at the exact covered position. Historical evidence stays bound to its original authority. The new store rotates managed epochs, clears retired claims, schedules recovery and retains attempt counters. No business callback runs during verification.

### Recovery decisions

- **Before publication.** A confirmed rollback leaves the target absent or blocked. Check the marker, source identity, inventory, empty target and any sequence reservation under exclusion. Retry only the identical reviewed plan. Any discrepancy requires investigation and a fresh isolated target. Before any new acceptance or effect, an independently verified predecessor can resume only under PR-082 after excluding the target and fencing stale capabilities.
- **Lost reply or uncertain commit.** Run `status` with the original file and hash on the same endpoints before opening access. A verified receipt resolves the ambiguity. Do not repeat publication after success. Exit 64 denotes incorrect usage. Exit 2 means the operation is unverified. It does not prove rollback. Keep both sides fenced until independently resolved.
- **After verified publication.** Back up and verify the new format. Provision fresh application identities only on the target. Switch every service together and test cold recovery, deduplication with original keys, outstanding work, receipts, queue positions and capacity. Keep both old databases isolated. Never give an old binary access to the new target.
- **After any acceptance or external effect.** Recover forward on the new store or reconcile all later writes and external effects against a verified restore under PR-082. A pre-switch physical receipt is intentionally invalid after new writes. Do not use `status` as a live health check. Never revert routing to a stale source or blindly resend a publication.

Rehearse on disposable data with `dotnet test tests/OrcaCore.Providers.SqlServer.Tests -c Release -p:DagMaintenance=true --filter FullyQualifiedName~SqlServerConversion` and a distinct `--artifacts-path`. The [hosted predecessor probe](lab/legacy-probe.py) takes a fresh scratch directory as its single argument and exercises two original workflow snapshots against the candidate. It requires Docker and the pinned predecessor commit in local Git history.

## Ordinary distributed admission

The unreleased schema seal changes. A predecessor must have no ordinary state and starts with an empty ordinary table on a fresh target. Fail closed on a journal or shape mismatch. Include the table in target reconciliation and pre-publication emptiness checks. Do not mix old and new workers. Preserve the entire store, authorities, receipts, budget floors and charge history together in backup. Never restore a subset, change incarnation in place or truncate budgets to downgrade. Before activation, rehearse offline remapping and revalidation of outstanding references. Until then roll back only to the complete quiesced pre-feature snapshot with its matching binary. See the [transaction contract](../../add-shared-execution-resource-limits/artifacts/stage-24-transaction.md).

The Stage 2.5 seal also includes the ordinary wait index. Pre-feature conversion requires an empty target wait table and includes it in reconciliation. Preserve blocked checkpoints, authority waits, their budget sequence and index rows together. An outstanding wait cannot be rolled back by clearing a table. See the [durable wait contract](../../add-shared-execution-resource-limits/artifacts/stage-25-parking.md).
