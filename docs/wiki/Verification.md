# How to read verification results

[Wiki home](Home.md) · [RC1 progress](../../README.md#road-to-rc1) · [Deployment checklist](../v1-acceptance-checklist.md)

Suppose an event and a timer both try to resume one wait. Each check answers a different question.

| Question | Method | Follow the evidence |
| --- | --- | --- |
| Can the protocol admit two winners? | TLC explores a finite TLA+ configuration. A deliberately broken variant should produce a counterexample for the named invariant. | [Wait ownership](../../verification/tla/wait-ownership/full-bound-results.md) |
| Can a sequence of operations break ownership? | FsCheck generates histories and reduces failures to smaller reproductions. Keep the seed and reduced history. | [Wait histories](../../verification/engines/WaitProperties/README.md) |
| Does execution order change the outcome? | Coyote controls scheduling in rewritten copies. Preserve a failing trace and identify any uncontrolled operation. | [Controlled schedules and native limits](../../verification/engines/CoyoteProbe/README.md) |

For **DAGs**, follow [Lean's theorem map](../../verification/lean/TRACEABILITY.md) from a requirement to its model assumptions and corresponding C# methods. The [production checks](../../verification/lean/PRODUCTION.md) compare concrete histories and test restart behavior. A proof about the model leaves database and deployment behavior to those checks.

## Reproduce an engine check

Use PowerShell 7.3 or later with the repository SDK. From the root, choose a writable scratch directory outside the checkout.

```powershell
$scratch = Join-Path ([IO.Path]::GetTempPath()) 'orca-verification'
./verification/engines/Invoke-EngineChecks.ps1 -ScratchRoot $scratch -Suite Properties
```

Inspect the new evidence directory's `run.json` for the source revision, local changes, SDK and result. For a failure retain the directory, logs and traces before rebuilding. The [runner guide](../../verification/engines/README.md) documents schedules, protocol checks and Docker-backed histories.

Before relying on a result, compare the tested revision, configuration, provider version and platform with your deployment. The [coverage map](../../verification/engines/Coverage.md) lists exclusions.
