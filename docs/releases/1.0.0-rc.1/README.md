# OrcaCore 1.0.0-rc.1

**The optimized RC1 is published as a prerelease**, with an [immutable GitHub release](https://github.com/dekrevedko/Workflow-orca/releases/tag/v1.0.0-rc.1) and all twelve packages on NuGet.org and GitHub Packages. Its package source is `2445b284`; stable 1.0.0 remains pending. The owner accepted the [local access and alert drills](operations.md#local-access-and-alert-qualification) for library qualification. Each actual deployment still requires [its own access and alert checks](operations.md#staging-access-and-alert-delivery). The earlier candidate builds below share this version but have different bytes; use the optimized release assets and checksums.

## Optimized RC1

| Identity | Value |
| --- | --- |
| Source | [`2445b2847fb98e89d832fc1c7d14eeeaada6b870`](https://github.com/dekrevedko/Workflow-orca/commit/2445b2847fb98e89d832fc1c7d14eeeaada6b870) |
| Source tree | `b79c2b80a81948d624ce6c979d5dc9f7752d8923` |
| CI output | [Build and native checks](https://github.com/dekrevedko/Workflow-orca/actions/runs/49220946989) · [Archive 16721778853](https://github.com/dekrevedko/Workflow-orca/actions/runs/49220946989/artifacts/16721778853) |
| Archive SHA-256 | `f92675c4ddcc96d765cf4929451d6e0435aa9b07184c324b74ef50f76d4bcfa8` |
| Verification inputs | [Build record](optimized/build.json) · [Package hashes](optimized/SHA256SUMS) |

An independent review downloaded the archive again and checked each package
identity, dependency declaration and compiled public API against the frozen
contract. The native receipts matched 415 source files, 23 harness files,
the package hashes and the selected DLLs. The review found only the expected
warnings from the trimming and AOT controls.

| Check | Result for these bytes or their recorded source |
| --- | --- |
| [Unit and infrastructure](https://github.com/dekrevedko/Workflow-orca/actions/runs/49220946989/job/151422212695) | 691 ephemeral, 320 durable, 330 provider certification and 329 infrastructure tests passed. |
| [Database providers](https://github.com/dekrevedko/Workflow-orca/actions/runs/49220946989/job/151422212429) | 366 PostgreSQL, 384 experimental SQL Server and 13 integration tests passed. |
| [Clean consumer and package acceptance](https://github.com/dekrevedko/Workflow-orca/actions/runs/49220946989/job/151431074062) | 34 criteria, 94 compiled rows and both packaged journeys passed. |
| [Native evidence](optimized/native.json) | 392 cases passed. Windows Server 2025 and Ubuntu 24.04 x64 each ran 84 JIT, 56 trimmed and 56 Native AOT cases under the [ephemeral recipe](../../ephemeral-native-support.md). Durable and DAG deployments remain JIT only. |
| [Engine verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49221022622) and [Lean DAG verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49221025853) | Both passed at the package source, including database histories and mutation controls. |
| [PostgreSQL operations](operations.md#optimized-rc1-qualification) | All 312 sustained windows, four short repetitions, 20 worker-loss trials and two isolated operator drills passed. |

Use a fresh restore cache. The two earlier RC1 providers cannot read
shared governance rows written by this build. Use the [cutover and restore
rules](operations.md#what-changed). The full release workflow packs from
source. Verify all twelve package hashes before distribution. A new archive
with different package bytes needs separate qualification even at this version.

### Verify the optimized packages

Run these commands from the checkout containing this evidence. The download
uses a new directory and the API check reads the compiled assemblies in the
archives. The operator drill uses a disposable PostgreSQL container.

```powershell
$work = Join-Path ([IO.Path]::GetTempPath()) ("orca-rc1-" + [guid]::NewGuid())
gh run download 49220946989 -n orcacore-packages -D "$work/packages"
if ($LASTEXITCODE) { throw 'RC1 archive download failed.' }
./eng/qualification/Test-Rc1.ps1 -Optimized -PackageDirectory "$work/packages" -EvidenceDirectory "$work/api"
$image = 'sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4'
./eng/qualification/Invoke-Rc1WorkerLoss.ps1 -Optimized -OperatorDrill -PackageDirectory "$work/packages" -EvidenceDirectory "$work/operator" -Image $image
./eng/qualification/Invoke-Rc1WorkerLoss.ps1 -Optimized -PackageDirectory "$work/packages" -EvidenceDirectory "$work/loss" -Image $image -Repetitions 20
```

## First rebuild history

**Superseded rebuild** · [Replacement source](https://github.com/dekrevedko/Workflow-orca/commit/c25899c89e75579c1a3d1cf1d2d303dbb0b91807) · [New package hashes](rebuild/SHA256SUMS) · [Build record](rebuild/build.json) · [Qualification run](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181447343)

**The [full-hour campaign](operations.md#rebuilt-rc1) failed qualification.** Both servers recovered all expected effects but exceeded the 60-second recovery limit. Ubuntu and Windows 11 also missed load targets. At the time the replacement kept the then-unpublished version and changed the package bytes. Use a fresh package cache and check both the commit and the hashes. [Staging access and alert delivery](operations.md#reference-deployment-drills) require validation in the target environment. At that checkpoint publication was on hold; the later optimized build is the published RC1.

The [storage and recovery rerun](operations.md#postgresql-scalability-rerun) passed all 302 windows across three one-hour campaigns. Restore to drain took 13.73–19.07 seconds. The fixes are in diagnostic packages built from `46d9b6ba`. Both archived RC1 builds predate the PostgreSQL storage change and cannot read the new shared rows.

## Replacement package review

The [second build](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181447343) uses commit `c25899c89e75579c1a3d1cf1d2d303dbb0b91807`, tree `bd8652158a07624d1c1bd78923defe695076d9c7`. The [package archive](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181447343/artifacts/16705362422) has SHA-256 `897dc83223e04db8b54a129cb12944714feb311b32b41076f549b35c9dba1401`. The original archive and its checksums remain separate below.

| Check | Result on the rebuild |
| --- | --- |
| [Build and unit tests](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181447343/job/151295062106) | 691 ephemeral, 319 durable, 330 in-memory provider and 329 infrastructure tests passed. |
| [Provider tests](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181447343/job/151295062477) | 365 PostgreSQL, 384 SQL Server and 13 integration tests passed. SQL Server remains experimental. |
| [Package acceptance](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181447343/job/151303939979) | 34 criteria, 94 compiled test rows, both packaged journeys and the clean consumer passed. The local API check matched the approved signatures in all twelve archives. |
| [Native reports](rebuild/native.json) | 392 ephemeral cases passed across Windows Server 2025 and Ubuntu 24.04. Each host passed 84 JIT, 56 fully trimmed and 56 native AOT cases. These cases exclude live event delivery and outgoing publication. |
| [Extended engine checks](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181472819) and [Lean DAG checks](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181475276) | Both passed at the same commit, including database histories and mutation controls. |
| [Worker loss](rebuild/worker-loss.jsonl) and [operator drills](rebuild/operator-drills.jsonl) | Twenty worker-loss trials passed in 446.871 seconds. Two isolated role, termination, quarantine, poison, local notification and backup drills passed. Staging remains open. |

An independent review downloaded the hosted artifact again. It matched the recorded archive and all twelve packages, 25 internal dependency edges and 34 external version declarations. Each native report matched 413 source files, 23 harness files, the package inventory and three selected DLLs. The review covers those artifacts and hosted checks. It does not certify the separate sustained runs, arbitrary consumer environments or reproducible builds.

To verify the rebuild, download `orcacore-packages` from run `49181447343` into an empty directory. Use `-Rebuild` with both `eng/qualification/Test-Rc1.ps1` and `eng/qualification/Invoke-Rc1WorkerLoss.ps1`. Omitting the switch selects the original build. The [load auditor](../../../eng/qualification/check_rc1_load.py) accepts the replacement source through `--source` and its checksum file through `--checksums`.

## Original build history

**Original qualification build** · [Candidate source](https://github.com/dekrevedko/Workflow-orca/commit/98036f1c81338b7f85e3dc75ba39b5059e559a67) · [Twelve package hashes](SHA256SUMS) · [Support scope and API freeze](compatibility.md)

**Historical hold on the original build.** The [sustained runs](operations.md#sustained-load) stopped on ambiguous leases and an unexpected duplicate wait. The original qualification below covers the shorter tests. Retain these checksums for comparison with any replacement build.

At that checkpoint Preview.4 was the published baseline and this original build had no public release. These results cover the original build only. GitHub Actions artifacts are subject to retention limits.

## Identify the build

| Identifier | Value |
| --- | --- |
| Source | `98036f1c81338b7f85e3dc75ba39b5059e559a67` |
| Git tree | `b772851b9df909e33bf7aaddf33216ab6ec086e0` |
| Hosted build | [Workflow 49075528032](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075528032) |
| Package archive | [orcacore-packages](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075528032/artifacts/16661056691) |
| Artifact SHA-256 | `61fb4ebaacf013187332d5777ef52c3fcc34136b26341f941678ab7636abef5c` |

The archive digest identifies the GitHub artifact. Use the manifest above to verify the individual NuGet packages after extraction. Rebuilding from the same source requires a new comparison and qualification record.

## What passed

- [Build and unit checks](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075528032/job/150958556187) included 691 ephemeral, 319 durable, 330 in-memory provider certification and 329 infrastructure tests. The engine line coverage gate passed.
- [Provider and integration checks](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075528032/job/150958555980) passed 365 PostgreSQL, 384 SQL Server and 11 integration tests.
- [Package acceptance](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075528032/job/150966057082) passed all 34 criteria, 94 compiled rows and both packed journeys. The clean consumer and publication controls ran on the candidate feed.
- The [engine campaign](verification.md) passed on the candidate source. It reproduced 6,200 generated cases, seven negative controls, 525 controlled paths and 26 TLC profiles. Both shutdown orderings occurred under strict control on a resident lane. Of 100 native shutdown iterations, 12 crossed lane lifetimes.
- Local checks compared the source and SHA-256 of every archive, all internal package edges and the compiled signatures of all twelve assemblies against the approved fixtures. Six provider port and diagnostic catalog tests passed separately. These checks do not establish third-party dependency compatibility for arbitrary applications.

## Native and recovery limits

The [six-cell gate](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075528032/job/150968472153) matched every archive digest and source revision across all six reports. The ephemeral application used `OrcaCore`, `OrcaCore.Core` and `OrcaCore.Engine.Ephemeral`. The [report hashes](native.json) identify 392 passed cases.

| x64 host | JIT | Fully trimmed | Native AOT |
| --- | ---: | ---: | ---: |
| Windows Server 2025 | 84 | 56 | 56 |
| Ubuntu 24.04 | 84 | 56 | 56 |

See the [bounded recipe](../../ephemeral-native-support.md) for exclusions. Durable and DAG deployments target JIT. Two local PostgreSQL repetitions completed 96 timed runs in total and drained both fenced restores. Twenty further worker-loss trials passed. [Operational evidence](operations.md) records the topology, per-run results and untested boundaries.

## Independent package review

A separate review fetched the hosted archive again, verified its digest and checked every package against the local feed, the API reader copies and the recorded manifest. It matched 25 internal dependencies against the public contract and 34 external version declarations against the central package versions. ZIP integrity, package identity, license, source metadata and embedded source revision matched. Locally compiled DLLs differed bytewise from the hosted DLLs. These results apply to the exact hosted artifacts and establish no reproducible-build guarantee.

## Independent qualification decision

**Initial review passed within its original boundaries.** A separate reviewer checked the candidate tree, the three hosted runs and the raw local results. The review verified the six native reports against 413 source files, 23 harness files, twelve packages and three selected DLLs. It recomputed the throughput and latency of both 48-run trials, checked lease identity and deduplication through restore, and verified all 20 worker-loss logs and their final drains.

The local database runs used Windows 11 Pro with a Linux PostgreSQL container. They do not establish sustained throughput on Windows Server 2025 or Ubuntu 24.04, multi-day service behavior or operational readiness for a specific deployment. Production credentials, privileges, alert delivery and live failover require validation by the deployment owner. No release publication is authorized by this record.

## Recheck the original package bytes

Use a full clone with the candidate commit and the .NET SDK selected by the repository. From the repository root, choose a new directory for the results.

```powershell
$work = Join-Path ([IO.Path]::GetTempPath()) ("orca-rc1-" + [guid]::NewGuid())
gh run download 49075528032 -n orcacore-packages -D "$work/packages"
./eng/qualification/Test-Rc1.ps1 -PackageDirectory "$work/packages" -EvidenceDirectory "$work/api"
```

The signature reader expects Phase 0 filenames. The script makes byte-identical copies with those filenames only after checking the real version and hash. It reads the original DLLs from those copies.

## Rehearsal history

The [first attempt](https://github.com/dekrevedko/Workflow-orca/actions/runs/49075101783) failed when a process-wide meter callback modified a list during enumeration in a durable telemetry test. No candidate feed came from that attempt. The fix collects measurements concurrently and asserts against one snapshot. All five local repeats of the 319-test durable suite passed. Production source did not change.

[Operator walkthrough and load results](operations.md) · [1.0 acceptance gates](../../v1-acceptance-checklist.md) · [Previous published release](../0.1.0-preview.4/published-2026-12-05.md)
