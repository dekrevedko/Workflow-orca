# Independent Sol review of the ephemeral TLA+ coverage plan

**Verdict** Approved for planning and sequential case entry. E00 is first.

| Review input | Identity |
|---|---|
| Reviewer | Sol (`gpt-6.2-sol`) |
| Reviewed on | 2026-11-27 |
| Source base and fetched `origin/master` | `960c0383c6eef477d97630d39cb55ef4844a1f36` |
| Reviewed plan | [Engine protocol verification coverage plan](../implementation/tla-verification-coverage-plan-2026-11-27.md) |
| Plan SHA-256 | `8ca36c980dec5d0d9470d9b55ec3b3da1e6eef5a3cef2c4b40d1b6172f30d14f` |

I reviewed the case order, candidate bounds and tests against the compiled execution paths, owning requirements, project exclusions, existing model suites and verification workflows. The plan can close a case with adequate existing evidence. It reserves new models for specific unresolved ordering questions and requires named witnesses, independent oracles and qualified controls. The fetch and integration cadence accounts for concurrent master changes and requires rechecking affected evidence and review assumptions. [Protocol verification guide](../../verification/tla/README.md) · [Post-interpreter-removal inventory](../../openspec/changes/reshape-developer-facing-interfaces/artifacts/phase-g/coverage.md)

The revised plan addresses the review findings.

- The inventory distinguishes compiled public execution from excluded fixtures and internal compatibility policies. Public `Parallel` and `ForEach` coverage uses `WhenAll` and `WhenAllOutcomes`. The existing wait-model result remains bounded historical evidence pending a current-source correspondence check. [Public join facade](../../src/OrcaCore.Abstractions/Authoring/BranchAuthoringFacades.cs) · [Core test exclusions](../../tests/OrcaCore.Core.Tests/OrcaCore.Core.Tests.csproj) · [Wait qualification](../../verification/tla/wait-ownership/full-bound-results.md)
- Deadline election, decision notification, physical return and capacity release remain distinct. The initial clock abstraction leaves backwards-UTC rearming to executable evidence or an explicit gap decision. Shutdown permits an atomic Open-to-Stopping transition, and a cleanup lease acquired at the zero check remains inside that gate. [Step election](../../src/OrcaCore.Engine.Ephemeral/Execution/StepAttemptDecision.cs) · [Compiled adapter](../../src/OrcaCore.Engine.Ephemeral/Execution/InMemoryExecutionStateAdapter.cs) · [Host lifetime](../../src/OrcaCore.Engine.Ephemeral/Hosting/EphemeralHostLifetime.cs)
- Grant and last-child schedules use real lane boundaries, and any replacement-obligation case requires a reachable source schedule. Retention separates the retirement seal from deferred physical cleanup. The TLC method distinguishes semantic stuttering from explicit quiescent actions and checks for unexpected internal deadlock. [Resource continuation](../../src/OrcaCore.Engine.Ephemeral/Execution/InMemoryExecutionStateAdapter.Resources.cs) · [Instance lane](../../src/OrcaCore.Engine.Ephemeral/Execution/InstanceExecutionLane.cs) · [Retention coordinator](../../src/OrcaCore.Engine.Ephemeral/Execution/EphemeralRetentionCoordinator.cs)

This review used source and existing evidence. It ran no TLC profiles, C# tests or CI jobs and establishes no runtime qualification. At each case entry, a separate Sol review must examine the synchronized source tree, requirement anchors, synchronization boundaries, reachability of the proposed schedules, finite bounds and fairness, expected counterexamples, and actual test discovery before implementation. Review the final correspondence and evidence before closing the case.
