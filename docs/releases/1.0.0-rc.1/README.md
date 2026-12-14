# OrcaCore 1.0.0-rc.1

**Unpublished rebuild under qualification** · [Replacement source](https://github.com/dekrevedko/Workflow-orca/commit/c25899c89e75579c1a3d1cf1d2d303dbb0b91807) · [New package hashes](rebuild/SHA256SUMS) · [Build record](rebuild/build.json) · [Qualification run](https://github.com/dekrevedko/Workflow-orca/actions/runs/49181447343)

The replacement keeps the unpublished version and changes the package bytes. Use a fresh package cache and check both the commit and the hashes. [Staging access and alert delivery](operations.md#reference-deployment-drills) require validation in the target environment. Publication remains on hold.

## Original build history

**Original qualification build** · [Candidate source](https://github.com/dekrevedko/Workflow-orca/commit/98036f1c81338b7f85e3dc75ba39b5059e559a67) · [Twelve package hashes](SHA256SUMS) · [Support scope and API freeze](compatibility.md)

**Publication on hold.** The [sustained runs](operations.md#sustained-load) stopped on ambiguous leases and an unexpected duplicate wait. The original qualification below covers the shorter tests. Retain these checksums for comparison with any replacement build.

Preview.4 remains the published baseline. These results cover a specific RC build. The candidate has no public package release or release tag. GitHub Actions artifacts are subject to retention limits.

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

## Recheck the package bytes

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
