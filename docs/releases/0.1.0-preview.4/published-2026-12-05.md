# Preview.4 publication verification — 2026-12-05

OrcaCore 0.1.0-preview.4 is published on NuGet.org and authenticated GitHub Packages.
The tag points to source `97dcd79ef070f47d37ee8697458a3f59a7706772`, tree `6dae800633ba982212859290697567c3c3f8805b`.
[GitHub release](https://github.com/dekrevedko/Workflow-orca/releases/tag/v0.1.0-preview.4) · [Source commit](https://github.com/dekrevedko/Workflow-orca/commit/97dcd79ef070f47d37ee8697458a3f59a7706772)

The full release workflow ran from workflow commit `b505c64f38d830535d429dd4fb26f9ba490df6f0`
with the source pinned above. It passed build and tests, the 75% engine coverage
gate, integration and real-provider tests, and package-only consumers. The DAG
and protected companion journeys passed, and the release run verified 94
compiled test rows across all 34 Task 8.10 criteria.
[Full release workflow](https://github.com/dekrevedko/Workflow-orca/actions/runs/47593733696)

## Native qualification

| Native host | Self-contained JIT | Full trimming | Native AOT |
|---|---:|---:|---:|
| Windows Server 2025 / win-x64 | 84/84 | 56/56 | 56/56 |
| Ubuntu 24.04 / linux-x64 | 84/84 | 56/56 | 56/56 |

All 392 cases reported the release version, the pinned source and tree,
and all twelve original asset SHA-256 hashes. An independent replay validated
the six reports and matched 411 product/build inputs and
23 harness inputs to the pinned Git commit. The workflow
completed these cells and their aggregate before creating the release.

Native support covers the selected ephemeral recipe and its documented closure.
[Recipe and limits](../../ephemeral-native-support.md)

[Native evidence bundle](native-qualification-v0.1.0-preview.4.zip), SHA-256
`76bee2e138c99a45ea7342b4581d8116b88af2105b9a5583293e112d0d0da501`.

## Registry verification

- **NuGet.org** listed all twelve versions with the pinned repository commit.
  The hosted clean consumer returned `42`. A second external consumer repeated
  the restore from NuGet.org, checked cache origins and source metadata, and
  matched every packaged DLL to the release assets. NuGet.org adds a repository
  signature to its archives. [Hosted verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/47593733696/job/145914573338)
- **GitHub Packages** restored all twelve from its authenticated source mapping
  into a fresh cache. Each archive matched the original release SHA-256, and
  the consumer returned `42`. [Hosted verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/47593733696/job/145914573323)

[Machine-readable receipt](published-2026-12-05.json) · [Installation and authentication](../../packages.md)

| Package | NuGet.org version |
|---|---|
| OrcaCore | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore/0.1.0-preview.4) |
| OrcaCore.Core | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Core/0.1.0-preview.4) |
| OrcaCore.Engine.Ephemeral | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Engine.Ephemeral/0.1.0-preview.4) |
| OrcaCore.Runtime.Protocol | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Runtime.Protocol/0.1.0-preview.4) |
| OrcaCore.Provider.Abstractions | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Provider.Abstractions/0.1.0-preview.4) |
| OrcaCore.Engine.Durable | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Engine.Durable/0.1.0-preview.4) |
| OrcaCore.Durable.Hosting | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Durable.Hosting/0.1.0-preview.4) |
| OrcaCore.Providers.InMemory | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Providers.InMemory/0.1.0-preview.4) |
| OrcaCore.Providers.PostgreSql | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Providers.PostgreSql/0.1.0-preview.4) |
| OrcaCore.Providers.SqlServer | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Providers.SqlServer/0.1.0-preview.4) |
| OrcaCore.Dag | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Dag/0.1.0-preview.4) |
| OrcaCore.Dag.Hosting | [0.1.0-preview.4](https://www.nuget.org/packages/OrcaCore.Dag.Hosting/0.1.0-preview.4) |
