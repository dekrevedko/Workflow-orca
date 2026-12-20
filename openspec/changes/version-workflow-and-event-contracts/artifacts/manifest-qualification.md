# Contract manifest qualification

Local checks used .NET SDK 10.0.403 on Windows 11 x64, with the compiler and event contracts under development on top of design commit `9ee9ec1d`. The packages and test results describe a working tree, not a release build from a clean commit.

| Check | Result |
| --- | --- |
| `dotnet test tests/OrcaCore.Core.Tests -c Release --filter FullyQualifiedName~WorkflowContractManifestTests` | 10 passed. Includes role swaps with unchanged structural fingerprint, identical wire schemas with different nominal proofs, distinct local types in two assembly load contexts with identical canonical bytes and hash, and changed wire names. |
| Build `tests/OrcaCore.DeveloperSurface.Guards/CompileFixtures/NativeMetadata` in Release, run each `NativeMetadataApiGuards` InlineData case in a fresh process plus `strong-legacy`, `strong-default`, `strong-metadata`, `golden-legacy`, `golden-generated` | 46 passed. Both golden outputs matched byte for byte and the three strong-type outputs matched. The compiler fixture separately compared generated and reflection manifest bytes. |
| Build all product projects in Release, run `eng/Pack-Packages.ps1 -Version 0.0.0-phase0 -NoBuild -OutputDirectory <feed>`, then `eng/Test-Packages.ps1 -Version 0.0.0-phase0 -PackageDirectory <feed>` | Twelve packages restored into a clean cache outside the repository. Typed workflow, DAG and Kubernetes companion smoke tests passed. |
| Run `python -B tools/ephemeral-native-assessment/support_v2/run_support.py --repository . --feed <feed> --work <fresh-work> --output <fresh-report> --flavor <flavor> --preflight` for each build flavor | JIT 64/64, trimmed 56/56 and Native AOT 56/56 cases passed. All publishes succeeded and package DLL hashes matched. The four trimming and eight AOT diagnostics matched the existing reviewed Windows handwritten-resolver counterexamples. |

The native runner rejected the local host at the final support gate because Windows 11 is outside the qualified host matrix. These results are development preflights only. They do not extend native support or qualify distributed event delivery. The preflight used a disposable Git index to omit a deleted source path from the runner’s file hash inventory while preserving its dirty-tree indication.

Nested static coverage includes a Durable typed publication in an untaken branch, an Ephemeral typed wait in an untaken branch, and separate signal-only and no-payload producer roles. Ephemeral retains its existing publication restriction.

## Integration and public API checks

Thirty targeted integration tests passed across `WaitOwnershipTests`, `PostgreSqlOwnershipTests`, the InMemory and PostgreSQL application journeys, and both `RuntimeSignalTests.Issue125` cases. Host fixtures declare only the signal readers used by each test. The assertions were preserved.

The Release package capture used `capture-public-api-candidate.ps1` and `capture-package-source-provenance.ps1` in `tests/OrcaCore.DeveloperSurface.Guards` with separate scratch destinations. The candidate changes for independent review under `Fixtures` are

- `PublicApi/v1/OrcaCore.Durable.Hosting.api.txt` adds four typed and payloadless reader/writer registration overloads.
- `PublicApi/v1/OrcaCore.Provider.Abstractions.api.txt` adds five digest properties to start and intent records.
- `PublicApi/v1/OrcaCore.Runtime.Protocol.api.txt` adds twelve properties for event, start, wait and execution records.
- `package-source-provenance.json` updates source hashes for all twelve projects including DAG child contract binding.

All 21 public additions are additive. Explicit internal forwarding preserves the existing public `StartOrDeliver<T>` accessors. Any further source edits require a fresh provenance comparison.
