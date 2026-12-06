# Preview.4 PostgreSQL worker recovery rehearsal

This pilot exercises the worker-loss row of the
[1.0 acceptance checklist](../../../docs/v1-acceptance-checklist.md) with the
published `0.1.0-preview.4` packages and a disposable PostgreSQL 17 database.
The package source is `97dcd79e`. The rehearsal starts from the reviewed
`90dbb335` documentation and qualification baseline.
[Published package receipt](../../../docs/releases/0.1.0-preview.4/published-2026-12-05.md)

## Run the rehearsal

Use PowerShell 7, Docker with Linux containers, the SDK selected by
`global.json`, and access to NuGet.org and the PostgreSQL container image.
Run from the repository root.

```powershell
./eng/qualification/PostgreSqlPreview4/Invoke-Pilot.ps1
```

The runner copies the application to a new directory outside the repository,
restores using a NuGet.org-only configuration and an empty cache, and records
the origin, version, source commit, and SHA-256 of all nine OrcaCore packages in
this application's closure. It builds the copied application with warnings as
errors and runs three repetitions against distinct schemas. Use
`-Repetitions 1` for a single execution. The runner prints the evidence
directory and removes its own loopback-bound container and volume at exit.

## Observed boundaries

1. With only the first worker running, the controller starts a typed DAG with
   a protected child and a dependent child. The protected step records the
   first worker's PID and parks on an application event wait inside the
   capacity-one lease scope.
2. The second worker starts. Two more DAG runs are submitted concurrently.
   All three runs have stable child IDs, one unit is reserved, and two requests
   are queued before the first worker is killed.
3. The controller reopens all three runs and replays their start keys using fresh
   handles. The held child, wait, and exact lease ticket survive. An event and its
   redelivery exercise accepted and duplicate ingress. The surviving worker
   resumes the protected child, and the typed dependent output identifies both
   workers.
4. A queued run parks with a fresh ticket. A replacement worker starts while the
   survivor is still live. The survivor then stops gracefully so the replacement
   must resume that run and execute the final queued run. Outputs are `42`,
   `43`, and `44`. The pilot verifies all original child identities and observes
   zero reserved units, queued requests, and outstanding lease obligations.

Workers are separate processes on the same machine with a shared PostgreSQL
database. The controller uses public DAG, workflow, ingress, and advanced lease
diagnostics APIs. Only the worker processes start hosted engine services.

## Results

Three primary repetitions and one independent repeat passed on PostgreSQL
17.10 using the .NET 10.0.403 SDK on Windows x64 with Linux Docker. The
nine restored NuGet.org archive hashes match the preview.4 publication
receipt. The structured record retains the harness hashes, PostgreSQL image
ID, process identities, and observations at each barrier.
[Evidence](evidence-2026-12-05.json)

| Repetition | Worker kill to original DAG terminal | First release to next application wait | Second release to final application wait | Pilot duration |
|---|---:|---:|---:|---:|
| 1 | 4.55 s | 59.78 s | 60.71 s | 132.41 s |
| 2 | 4.74 s | 59.70 s | 60.73 s | 132.38 s |
| 3 | 4.84 s | 59.06 s | 60.70 s | 132.44 s |
| Independent | 4.84 s | 59.10 s | 60.70 s | 132.46 s |

The handoff clocks begin before event submission and end when the controller
observes the successor's committed application wait. They include the
predecessor's workflow completion and dependent node. The one-minute cadence
is consistent with the published runtime's reservation recovery sweep. The
pilot covers ordered recovery and capacity conservation at one small workload.
The production load and recovery thresholds and backup/restore exercise remain
open. [Published sweep interval](https://github.com/dekrevedko/Workflow-orca/blob/97dcd79e/src/OrcaCore.Durable.Hosting/DurableHostedServiceOptions.cs#L97)

A negative control suppressed the first worker kill in a disposable copy.
The copy reached the same two-host competing-lease barrier and failed when
the assertion found that the original worker was still alive.
