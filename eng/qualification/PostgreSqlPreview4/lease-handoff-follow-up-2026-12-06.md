# PostgreSQL lease handoff follow-up

Status: RECORD. Measured on 2026-12-06 from master base `7d125ce0` after
its three post-merge workflows passed. The fix and source tests were
independently approved at tree `080e9b3c48dc8168471d16e51de1268ae8037fe8`
and committed as `6e843a5576fec0fbd72f80cfd6def873017b776a`.
[Original preview.4 pilot](README.md)

## Reproduction and cause

The preview.4 package closure from `97dcd79ef070f47d37ee8697458a3f59a7706772`
was identical in both trials. A disposable copy of the pilot set
`DurableHostedServiceOptions.OperationalSweepInterval` to eight seconds
on the workers for the second trial. The handoff moved from about 60
seconds to about eight seconds with that change alone.

Governance commits the successor's reservation when the previous lease
is released. The parked successor previously had no new continuation
after its earlier work drained. The sweep found the reservation, adopted
it against the waiting workflow and wrote a durable continuation. With
the sweep absent, the new regression reached the committed promotion
on the base and failed at the successor's missing application wait.

Release, upward resize and confirmed stop now queue a bounded local hint
after the governance commit. The continuation pump revalidates the
persisted owner, wait and lease before it uses the existing fenced
adoption command to write a durable continuation. The operational
sweep can still recover reservations if hints are lost, if adoption
loses a race with another commit, or if a client-only process promotes a
waiter.

## Packaged PostgreSQL rehearsal

The rehearsal used PostgreSQL 17.10 from image
`sha256:dc17045ccfd343b49600570ea734b9c4991cf1c3f3302e67df51e3b402dd55c4`,
Linux Docker on Windows x64, and the .NET 10.0.403 SDK. All seven rows
passed. Each exercised three concurrent runs, a capacity-one pool, an
abrupt worker loss, and a replacement that overlapped the survivor
before its graceful stop. All original child identities survived, the
held lease was preserved across the crash, the dependent outputs were
42, 43 and 44, and the pool ended with zero reservations, queued
requests and outstanding obligations.

The candidate was packed at `0.1.0-leasewake.local.1` from a clean
checkout of the fix. The disposable pilot copy pinned that version
and mapped OrcaCore to the private feed and third-party packages to
NuGet.org. Each fresh restore checked the same nine-package closure,
its local source, nuspec commit and archive checksums. The candidate
packages were unsigned. The sweep-disabled copy omitted only the
operational sweep hosted service on each of the three worker starts.
The controller, worker handshake and scenario assertions were unchanged.

| Trial | Kill to original DAG terminal (s) | First handoff (s) | Second handoff (s) | Pilot drain (s) |
|---|---:|---:|---:|---:|
| Preview.4, 60 s sweep | 4.685 | 59.846 | 60.561 | 131.886 |
| Preview.4, 8 s sweep | 4.630 | 7.794 | 8.596 | 27.984 |
| Candidate, default 1 | 4.645 | 4.527 | 5.069 | 21.629 |
| Candidate, default 2 | 4.588 | 4.459 | 6.021 | 23.099 |
| Candidate, default 3 | 4.659 | 4.542 | 5.018 | 21.693 |
| Candidate, sweep disabled | 4.758 | 4.648 | 5.009 | 21.698 |
| Candidate, independent default | 3.713 | 3.598 | 5.557 | 21.294 |

The handoff clocks start before release-event submission and end when
the controller observes the successor's committed application wait.
They include the predecessor's remaining workflow and the time to
observe committed progress. The sweep-disabled run establishes that
this scenario completes through the normal continuation path. The
sample covers a small fixed workload. Production tail latency under
contention or hint saturation remains a separate qualification.

## Source validation

- Release solution build with warnings as errors passed from the staged
  tree and from the clean packaging checkout.
- All three no-sweep cases passed in independent review. Hosting
  passed 171 cases, in-memory provider certification 318 and Infrastructure
  329. PostgreSQL and SQL Server each passed 89 targeted resource protocol
  and companion terminal report cases.
- Strict OpenSpec validation passed 42 items. The canonical provenance
  guard passed with 269 records, 72,325 bytes and digest
  `aa0d28c28d98cb6a5f53856bc8f1a9d0b6029b7d461c3fedb01df2dfd93f3957`.
  The checkpoint is eligible for semantic approval and lists no pending
  canonical operations.

## Candidate archive checksums

```text
02cb1812589893ace5824ff930de43266fe89304b13b53ddad15276d6a1d4113  OrcaCore.0.1.0-leasewake.local.1.nupkg
16c78fd694848fe3d78ea019cabf8454948c7d20b0285e80bca783a4fa51e206  OrcaCore.Core.0.1.0-leasewake.local.1.nupkg
e2bbd71e90ff57603da3499703a3ac646ac9a11c1934e8e27fa1e0b0b5d819b1  OrcaCore.Dag.0.1.0-leasewake.local.1.nupkg
521dd7e0ec3f0d4b164d8360c131472af0ea86dc48c46e2558dbd9da4d7c5ba2  OrcaCore.Dag.Hosting.0.1.0-leasewake.local.1.nupkg
5babd733faa5e3dee8335ad87720d563ceb392cf874edf45b90a5de0b32928fe  OrcaCore.Durable.Hosting.0.1.0-leasewake.local.1.nupkg
704127ccf093f022ce58a8a6d116ab8f754705c9e726488bcf817e4d91aa4405  OrcaCore.Engine.Durable.0.1.0-leasewake.local.1.nupkg
306237181d3ed1a0ff289039096327b8b775080c92d986e7acd60625abb01214  OrcaCore.Engine.Ephemeral.0.1.0-leasewake.local.1.nupkg
7bd44beb969586a3b533c518533d76076e18680f0b2d2373f77e338aa67faefb  OrcaCore.Provider.Abstractions.0.1.0-leasewake.local.1.nupkg
f37c5ac52b990f6fa90b6361aa2ba3895d4d0593fb68248a6b2b03360773ce3b  OrcaCore.Providers.InMemory.0.1.0-leasewake.local.1.nupkg
b1d38ba3cac8c39ae2a1e7a16d5d91eebf050ca266fc2d5a4382d9e9f28348d8  OrcaCore.Providers.PostgreSql.0.1.0-leasewake.local.1.nupkg
ac2c27475a6d71966634842fcf5b6e53b21839f6cf6caa2a2a803b2a9de65d4f  OrcaCore.Providers.SqlServer.0.1.0-leasewake.local.1.nupkg
23513961251cbd0016c8ef528b40166613996be1d29d458efa12eb8ebd64011c  OrcaCore.Runtime.Protocol.0.1.0-leasewake.local.1.nupkg
```
