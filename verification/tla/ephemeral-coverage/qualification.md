# Reproduce ephemeral qualification

Use PowerShell7 from a clean committed checkout. Each output directory must be
new and nonexistent. The wrappers reject stale evidence, native failures, missing
or changed profile identities, wrong named violations and incomplete searches.
The registry contains nine compact suite descriptors with reviewed manifest
digests; it does not duplicate216 profile records.

```powershell
./scripts/verification/Invoke-EphemeralProtocolQualification.ps1 -Case E07
./scripts/verification/Invoke-EphemeralRuntimeQualification.ps1
./scripts/verification/Test-EphemeralQualification.ps1
./scripts/verification/Test-EphemeralWorkflowCoverage.ps1
```

Run every registered model suite into a fresh shared run root:

```powershell
$ErrorActionPreference = 'Stop'
Import-Module ./scripts/verification/EphemeralQualification.psm1
$runRoot = '.codex-run/ephemeral-all/' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
$suites = (Get-EphemeralSuiteRegistry ./verification/tla/ephemeral-coverage/qualification-suites.json).suites
foreach ($suite in $suites) {
    ./scripts/verification/Invoke-EphemeralProtocolQualification.ps1 -Case $suite.id -OutputDirectory "$runRoot/$($suite.id)"
    if ($LASTEXITCODE) { throw "Incomplete suite $($suite.id)" }
}
```

The seven-case workflow handles E01–E07; the existing start workflow handles both
start suites. Each profile keeps its model/configuration and current300-second,
1GiB single-worker budget. The seven jobs run on matching ephemeral/shared-input
changes, including model-only edits, to keep routing simple. The runtime job has
full Git history and preserves committed line endings for exact corpus guards.
A final aggregate success job refuses failed, skipped or cancelled dependencies.

Runtime qualification requires all reviewed E07 test display names. It permits
additional passing rows, while rejecting missing identities, duplicates, skips,
nonzero native exits, aborted/failed run summaries and inconsistent outcome
counters. Its package/API guards inspect current source/assemblies without an
externally supplied package feed. E06 retains the separate exact package-feed
proof; runtime success here does not establish a new native or provider run.

The path auditor supports deliberately simple positive quoted patterns, literal
characters, component-local `*` and a final subtree `/**`. Unsupported glob syntax
fails rather than receiving an approximate interpretation. Narrowed subtree,
removed event trigger and hardcoded matrix-case controls challenge the audit.

The [wait workflow](../../../.github/workflows/wait-ownership.yml) retains fresh28
focused/control profiles, six runner classifications and separately budgeted
twelve full-bound observer/profile jobs. E08's local historical compatibility
check authenticates the reviewed capture code before separating it from checker
execution. It is a closeout comparison, not a recurring CI restriction preventing
a later legitimate wait requalification. Full historical bounds stay explicit;
the six original joint searches remain inconclusive.
