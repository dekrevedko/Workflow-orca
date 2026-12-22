# Install and publish OrcaCore prerelease packages

Status: GUIDE. Requires .NET 10. APIs, provider schemas, and persistence formats can change.
Use the [runnable samples](../samples/README.md) for ephemeral, durable, and DAG composition.
The [readiness notes](production-readiness.md) identify the published package surface, source
qualification, and environment-specific deployment work.

Version `1.0.0-rc.1` is published as a prerelease on NuGet.org and GitHub Packages. The immutable GitHub release contains the optimized package assets and checksums. Stable 1.0.0 is pending. The exact RC1 packages passed the bounded ephemeral native recipe and the recorded library qualification.
[NuGet.org](https://www.nuget.org/packages/OrcaCore.Engine.Ephemeral/1.0.0-rc.1) ·
[GitHub release downloads](https://github.com/dekrevedko/Workflow-orca/releases/tag/v1.0.0-rc.1) · [RC1 evidence](releases/1.0.0-rc.1/README.md)

PostgreSQL is the v1 production storage target. SQL Server is experimental.
Both providers run the real-storage correctness suites.

### SQL Server source build

The current source build stores workflow facts and indexed records in a new SQL Server
schema. Pool and governance data still use separate shared documents. This change
does not qualify a throughput or latency target or alter the published RC1 packages.

For a new deployment, choose an unused schema and use matching host and provider
packages. For existing data, first check the [offline conversion guide](../openspec/changes/isolate-workflow-storage-contention/artifacts/cutover.md).
Only a verified `045b4caa` store is eligible. The converter is a separate maintenance
build. Installing the package cannot convert an existing database.

## Install in another project

Install the engine role you need directly from NuGet.org:

```powershell
dotnet add YourProject.csproj package OrcaCore.Engine.Ephemeral --version 1.0.0-rc.1
```

The application contracts package `OrcaCore` and internal kernel are transitive dependencies.
The [ephemeral guide](ephemeral-engine-developer-guide.md) shows registration and typed workflows.
For durable applications, reference `OrcaCore.Durable.Hosting` and the selected
`OrcaCore.Providers.PostgreSql` or `OrcaCore.Providers.SqlServer` package at the same version.
`OrcaCore.Providers.InMemory` is for development and testing.

Publication verified all twelve public package versions. A fresh consumer restored from NuGet.org and returned `42`. [NuGet.org verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49466710976/job/152277070587)

### Install from GitHub Packages

The additional NuGet feed is `https://nuget.pkg.github.com/dekrevedko/index.json`.
GitHub requires authentication even for public NuGet packages. For local use, provide
a classic personal access token with `read:packages` through a secret store or an
environment variable. Keep credentials out of committed configuration. Actions in
the linked repository use their `GITHUB_TOKEN` instead. See
[GitHub's registry guide](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry).

Use an explicit `NuGet.Config` to route OrcaCore packages to GitHub and other
dependencies to NuGet.org:

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="github" value="https://nuget.pkg.github.com/dekrevedko/index.json" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="github">
      <package pattern="OrcaCore" />
      <package pattern="OrcaCore.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

With `GH_PACKAGES_READ_TOKEN` already supplied securely, authenticate for this shell
and restore the project:

```powershell
$env:NuGetPackageSourceCredentials_github = "Username=YOUR_GITHUB_USERNAME;Password=$env:GH_PACKAGES_READ_TOKEN;ValidAuthenticationTypes=Basic"
dotnet add YourProject.csproj package OrcaCore.Engine.Ephemeral --version 1.0.0-rc.1 --no-restore
dotnet restore YourProject.csproj --configfile NuGet.Config
```

The [RC1 GitHub Packages verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/49466796745/job/152284276776) restored the package inventory with a fresh cache and matched downloaded hashes to the release assets. NuGet.org remains available without a GitHub credential. NuGet.org adds a repository signature, so its archive hash differs from the release asset even when the original entries match.

### Install from GitHub release downloads

Download and extract the `orcacore-packages` artifact from a successful CI run, or download all
twelve `.nupkg` assets and `SHA256SUMS` from a
[GitHub prerelease](https://github.com/dekrevedko/Workflow-orca/releases).
Keep the full set together so NuGet can resolve OrcaCore's package dependencies.

Register the extracted directory as a local NuGet source, then reference the desired role:

```powershell
# Replace the directory and version with those you downloaded.
dotnet nuget add source C:\packages\OrcaCore --name OrcaCore-local
dotnet add YourProject.csproj package OrcaCore.Engine.Ephemeral --version 1.0.0-rc.1
```

GitHub release downloads work without a package-registry credential. They are a directory feed
after download; the release URL itself is not a NuGet source.

NuGet.org publication uses [trusted publishing](nuget-publishing.md). Its final job verifies
all twelve packages on the public feed and runs the clean consumer before reporting availability.

## Build local packages immediately

From the repository root in PowerShell 7:

```powershell
./eng/Pack-Packages.ps1 -Version 0.1.0-preview.local.1 -OutputDirectory artifacts/my-packages
./eng/Test-Packages.ps1 -Version 0.1.0-preview.local.1 -PackageDirectory artifacts/my-packages
```

Use an empty output directory for each pack. The script packs exactly the twelve source projects
in the current package manifest, applies one prerelease version, records the source commit in
NuGet metadata, and writes SHA-256 checksums. `-NoBuild` is only for a current Release build.
The consumer check restores all twelve packages with a fresh cache outside the repository and
executes the typed ephemeral sample, asserting output `42`. For current candidate packages it
also executes the public in-memory DAG journey and the companion's protected terminal-report
journey with a simulated Job service. The companion check covers valid terminal evidence,
stale Job UID, nonterminal evidence, and trusted stop confirmation. Published preview feed
checks execute the ephemeral sample. Provider and real Kubernetes qualification have separate
evidence. The script leaves its temporary directory for inspection.

## Publish on GitHub

Open a pull request against `master`. CI runs the solution build (including benchmarks),
benchmark smoke checks, unit and acceptance suites, infrastructure contract guards, real PostgreSQL
and SQL Server tests, and integration tests. It also enforces the 75% engine line-coverage gate.
Only a successful run can upload the installable package artifact.

Use an unused prerelease version and the reviewed source commit. When publishing
the current workflow and source together, push a new prerelease tag on that
commit. To release an earlier commit already merged into `master`, dispatch
from `master` and pass the full source SHA:

```powershell
gh workflow run release.yml --ref master -f 'version=<unused-prerelease>' -f 'source-commit=<40-character-source-sha>'
```

The workflow reruns CI, the external consumer journeys, and all six native
cells on the exact feed. It creates the GitHub prerelease at the source commit
and verifies both registries with fresh consumers.

The [publishing guide](nuget-publishing.md) covers NuGet.org trusted publishing and
mirroring an existing prerelease to GitHub Packages without rebuilding it. The
registries use separate authentication and permissions. Signing, SourceLink, and stable API
compatibility remain outside this prerelease workflow.

## Issue #13 published compatibility boundary (preview.3)

User-approved corrected checkpoint `d8c55f3` and review-only child `25fa36c` qualify the selected
`OrcaCore` / `OrcaCore.Core` / `OrcaCore.Engine.Ephemeral` recipe described in
[the native support guide](ephemeral-native-support.md). The approved six-cell
candidate feed uses validation version `0.0.0-phase0`; it is not a published
package version. Preview.2 lacks `WorkflowJsonMetadata` and remains unsupported
for the earlier assessed trimmed/AOT profiles.

Preview.3 uses source commit `6b4ab95` and is verified on both registries.
[Native qualification 40998543857](https://github.com/dekrevedko/Workflow-orca/actions/runs/40998543857)
uses the exact release assets, matching all twelve package hashes. Install version
`0.1.0-preview.3` consistently across the selected closure. The earlier phase0
candidate remains source evidence; preview.2 is not a substitute for the metadata API.

The existing product `StrongStringValueJsonConverterFactory` is public for
ordinary generated strong-value DTOs. Keep product attributes; explicit context
converter options, including this factory, remain prohibited. The twelve-package
inventory grants no all-package native badge. Existing NuGet.org/GitHub Packages
authentication and published-version instructions above are unchanged.

## Issue #16 checkpointed source

The Task 3 checkpoint adds `WorkflowFailure.ExceptionType`, original business
exceptions in `WorkflowOutputUnavailableException.InnerException`, and passive
`WaitForSettlementAsync` on issued ephemeral handles. The
[resource-owner recipe](ephemeral-engine-developer-guide.md#issue-16-resource-release-recipe)
explains when per-instance settlement allows resource disposal and when a
host-wide join is required.

Preview.4 includes these APIs. Its bounded ephemeral recipe passed 392 cases in
JIT, full trimming, and Native AOT on Windows Server 2025 and Ubuntu 24.04 x64.
[Exact release qualification](releases/0.1.0-preview.4/published-2026-12-05.md#native-qualification)
