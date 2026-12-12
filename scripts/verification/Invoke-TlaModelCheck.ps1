[CmdletBinding()]
param(
    [string[]]$Profile = @('*'),
    [ValidateRange(1,3600)][int]$TimeoutSeconds = 300,
    [ValidateRange(128,4096)][int]$HeapMb = 1024,
    [string]$OutputDirectory,
    [Parameter(Mandatory)][string]$ModelDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z][A-Za-z0-9_]*$')][string]$ModuleName,
    [string]$ManifestPath,
    [switch]$CheckLivenessAtEnd
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$ModelDirectory = [IO.Path]::GetFullPath($ModelDirectory)
if (!(Test-Path -LiteralPath (Join-Path $ModelDirectory "$ModuleName.tla") -PathType Leaf)) { throw "Missing module $ModuleName.tla in $ModelDirectory" }
if (!$ManifestPath) { $ManifestPath = Join-Path $ModelDirectory 'profiles.json' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo ('.codex-run/' + $ModuleName + '/' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff')) }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath (Join-Path $OutputDirectory 'results.json')) { throw 'Evidence directory already contains results; choose a new directory.' }
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
$tools = & (Join-Path $PSScriptRoot 'Initialize-TlaTools.ps1')
$manifest = @(Get-Content -LiteralPath $ManifestPath -Raw | ConvertFrom-Json)
$selected = @($manifest | Where-Object { $n = $_.name; @($Profile | Where-Object { $n -like $_ }).Count -gt 0 })
if ($selected.Count -eq 0) { throw 'No profiles matched.' }
foreach ($pattern in $Profile) {
    if (@($manifest | Where-Object name -Like $pattern).Count -eq 0) { throw "Unknown profile: $pattern" }
}
$revision = (& git -C $repo rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve source revision.' }
$dirty = (& git -C $repo diff --binary HEAD | Out-String)
$dirtyHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($dirty)))
$sourceFiles = @(& git -C $repo ls-files --cached --others --exclude-standard -- src/OrcaCore.Engine.Durable src/OrcaCore.Providers.InMemory src/OrcaCore.Provider.Abstractions tests/OrcaCore.Engine.Durable.Tests src/OrcaCore.Engine.Ephemeral src/OrcaCore.Abstractions src/OrcaCore.Core tests/OrcaCore.Engine.Ephemeral.Tests tests/OrcaCore.TestSupport verification/tla scripts/verification .github/workflows/wait-ownership.yml .github/workflows/start-idempotency.yml .github/workflows/ephemeral-protocols.yml .github/workflows/durable-protocols.yml .github/workflows/durable-wait-handoff.yml openspec/changes/archive/2026-11-23-verify-ephemeral-wait-ownership-with-tla openspec/specs/wait-ownership-model-verification docs/specs/05-requirements-events-waits-timers.md docs/specs/16-requirements-durable-driver.md docs/specs/09-requirements-management-operations.md openspec/specs/durable-runtime openspec/specs/event-routing-and-waits openspec/specs/management-and-querying Directory.* global.json)
if ($ModuleName -in @('DurableStopHandoff','ContinuationReset','ContinuationOverlap','ContinuationOrigin','DurableWaitHandoff', 'ContinuationLease','EventTimeout','ResourceGrant','GrantOwnershipProof','LeaseDispatch','MultiPoolAdmission','ResourcePoolResize','DurableStepOutcome','LateProtectedStep','GrantWake','LeaseConfirmationRace')) {
    $sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- src/OrcaCore.Providers.PostgreSql src/OrcaCore.Providers.SqlServer src/OrcaCore.Runtime.Protocol src/OrcaCore.Durable.Hosting tests/OrcaCore.Hosting.Tests tests/OrcaCore.ProviderCertification tests/OrcaCore.Providers.PostgreSql.Tests tests/OrcaCore.Providers.SqlServer.Tests docs/durable-driver-lane-host.md .github/workflows/ci.yml)
}
if ($ModuleName -in @('LateProtectedStep','GrantWake')) {
    $sourceFiles += @('.github/workflows/late-protected-step.yml', 'openspec/specs/runtime-resource-governance/spec.md')
}
if ($ModuleName -eq 'LeaseConfirmationRace') {
    $sourceFiles += @('.github/workflows/lease-confirmation-race.yml', 'docs/specs/17-selected-mode-capability-matrix.md')
}
if ($ModuleName -eq 'DurableStopHandoff') {
    $sourceFiles += @('openspec/specs/durable-persistence-and-outbox/spec.md', 'openspec/specs/quality-and-verification/spec.md')
}
if ($ModuleName -eq 'DurableStepOutcome') {
    $sourceFiles += @('.github/workflows/durable-step-outcome.yml', 'openspec/specs/workflow-contracts/spec.md')
}
if ($ModuleName -in @('EphemeralAttemptElection','EphemeralRetryCapacity','EphemeralShutdown','EphemeralResourceGrant','EphemeralStructuredJoin','EphemeralContinuation','EphemeralRetentionEligibility')) {
    $sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- openspec/specs/quality-and-verification openspec/specs/workflow-authoring openspec/specs/workflow-contracts openspec/specs/structured-fiber-execution openspec/specs/runtime-resource-governance docs/implementation/tla-verification-coverage-plan-2026-11-27.md)
    $sourceFiles += @('tests/OrcaCore.DeveloperSurface.Guards/RecoveryCrosswalkGuards.cs', 'tests/OrcaCore.DeveloperSurface.Guards/Fixtures/section-07-r-declaration-crosswalk.json', 'tests/OrcaCore.DeveloperSurface.Guards/Fixtures/immutable-document-history.json', 'openspec/changes/reshape-developer-facing-interfaces/tasks.md')
}
if ($ModuleName -eq 'EphemeralShutdown') {
    $sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- openspec/changes/add-ephemeral-host-shutdown tests/OrcaCore.DeveloperSurface.Guards/CompileFixtures/EphemeralShutdownConstruction)
    $sourceFiles += @('tests/OrcaCore.DeveloperSurface.Guards/EphemeralShutdownSurfaceGuards.cs', 'tests/OrcaCore.DeveloperSurface.Guards/EphemeralShutdownTransitionGuards.cs')
}
if ($ModuleName -eq 'EphemeralResourceGrant') {
    $sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- tests/OrcaCore.DeveloperSurface.Guards/PackageSourceProvenance.cs tests/OrcaCore.DeveloperSurface.Guards/Fixtures/package-source-provenance.json tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json tests/OrcaCore.DeveloperSurface.Guards/capture-package-source-provenance.ps1 tests/OrcaCore.DeveloperSurface.Guards/pack-exact-package-feed.ps1 tests/OrcaCore.DeveloperSurface.Guards/PublicApiBaselineGuards.cs)
}
if ($ModuleName -eq 'EphemeralContinuation') {
    $sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- openspec/changes/repair-ephemeral-continuation-commit-boundaries openspec/specs/ephemeral-continuation-ownership tests/OrcaCore.DeveloperSurface.Guards tests/OrcaCore.Core.Tests/Contracts/EventEnvelopeContractTests.cs docs/specs/12-acceptance-criteria.md docs/specs/17-selected-mode-capability-matrix.md)
}
if ($ModuleName -eq 'ResourceGrant') {
    $sourceFiles += @('.github/workflows/durable-resource-grant.yml', 'docs/specs/10-provider-model-and-extensibility.md', 'docs/specs/12-acceptance-criteria.md', 'docs/implementation/00-stack-decisions.md')
}
if ($ModuleName -in @('DagChildJoin', 'DagChildStartCancellation')) {
    $sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- src/OrcaCore.Runtime.Protocol src/OrcaCore.Durable.Hosting src/OrcaCore.Providers.PostgreSql src/OrcaCore.Providers.SqlServer tests/OrcaCore.Hosting.Tests docs/specs/08-requirements-composition.md .github/workflows/dag-child-join.yml)
}
if ($ModuleName -eq 'DagExecution') {
    $sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- src/OrcaCore.Runtime.Protocol/Durable/Dag src/OrcaCore.Durable.Hosting/Dag verification/lean .github/workflows/lean-dag.yml openspec/changes/verify-dag-execution-contract)
}
if ($ModuleName -eq 'DagChildStartCancellation') {
    $sourceFiles += @('.github/workflows/dag-child-start-cancellation.yml', 'openspec/specs/durable-persistence-and-outbox/spec.md')
}
if ($ModuleName -in @('GrantOwnershipProof','LeaseDispatch','MultiPoolAdmission','ResourcePoolResize','ResourceGrant','GrantWake','LateProtectedStep','LeaseConfirmationRace')) {
    $sourceFiles += @('openspec/changes/reshape-developer-facing-interfaces/tasks.md')
    $sourceFiles += @('openspec/specs/runtime-resource-governance/spec.md', 'docs/specs/17-selected-mode-capability-matrix.md', 'docs/implementation/tla-resource-governance-verification-plan-2026-11-29.md', '.github/workflows/resource-governance.yml')
}
if ($ModuleName -eq 'ResourcePoolResize') {
    $sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- openspec/changes/grant-fifo-waiters-on-pool-upsize)
}
$sourceFiles += @(& git -C $repo ls-files --cached --others --exclude-standard -- docs/normative-source-map.md docs/prerelease-notes.md tests/OrcaCore.Core.Tests tests/OrcaCore.DeveloperSurface.Guards openspec/specs/durable-persistence-and-outbox openspec/specs/quality-and-verification openspec/specs/workflow-contracts .github/workflows/ci.yml)
$hashes = @($sourceFiles | Sort-Object -Unique | Where-Object { $_ -notlike '*/evidence/*' -and $_ -notlike '*_TTrace*' -and (Test-Path -LiteralPath (Join-Path $repo $_) -PathType Leaf) } | ForEach-Object {
    [ordered]@{ path = $_; sha256 = (Get-FileHash -LiteralPath (Join-Path $repo $_) -Algorithm SHA256).Hash }
})
$hashes | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $OutputDirectory 'source-manifest.json')
$results = [Collections.Generic.List[object]]::new()
foreach ($entry in $selected) {
    if ($entry.name -notmatch '^[A-Za-z0-9-]+$' -or $entry.config -notmatch '^[A-Za-z0-9-]+\.cfg$') { throw 'Invalid profile name/config.' }
    $run = Join-Path $OutputDirectory $entry.name
    New-Item -ItemType Directory -Force $run | Out-Null
    Get-ChildItem -LiteralPath $ModelDirectory -Filter '*.tla' | Where-Object Name -NotLike '*_TTrace*' | Copy-Item -Destination $run
    Copy-Item -LiteralPath (Join-Path $ModelDirectory $entry.config) -Destination $run
    $javaTemp = New-Item -ItemType Directory -Force (Join-Path $run 'java-tmp')
    $arguments = @("-Djava.io.tmpdir=$($javaTemp.FullName)", "-Xmx${HeapMb}m", '-XX:+UseParallelGC', '-cp', $tools.Jar, 'tlc2.TLC', '-workers', '1', '-seed', '1', '-fp', '0', '-metadir', (Join-Path $run 'states'), '-config', $entry.config)
    if ($CheckLivenessAtEnd) {
        $arguments += @('-lncheck', 'final')
    }
    $arguments += "$ModuleName.tla"
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $tools.Java
    $info.WorkingDirectory = $run
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($arg in $arguments) { $info.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $watch = [Diagnostics.Stopwatch]::StartNew()
    if (!$process.Start()) { throw 'Could not start TLC.' }
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $finished = $process.WaitForExit($TimeoutSeconds * 1000)
    if (!$finished) { $process.Kill($true); $process.WaitForExit() }
    $log = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
    $watch.Stop()
    $exitCode = $process.ExitCode
    $process.Dispose()
    $log | Set-Content (Join-Path $run 'tlc.log')
    $status = 'failed'
    $reason = 'Unexpected checker outcome.'
    $violations = @([regex]::Matches($log, 'Invariant (\w+) is violated\.') | ForEach-Object { $_.Groups[1].Value })
    $temporal = $log.Contains('Temporal properties were violated.')
    $trace = $log.Contains('The behavior up to this point is:') -or $log.Contains('The following behavior constitutes a counter-example:')
    $toolError = $log -match 'Parsing or semantic analysis failed|OutOfMemoryError|Error: Deadlock|Error: TLC threw|Error: Attempted|Error: Evaluating'
    if (!$finished -or $log -match 'OutOfMemoryError') { $status = 'inconclusive'; $reason = 'Time or memory budget exhausted.' }
    elseif ($entry.kind -in @('normal','positive-control')) {
        if ($exitCode -eq 0 -and $log.Contains('Model checking completed. No error has been found.') -and !$toolError -and !$temporal -and !$violations.Count) {
            $status = 'passed'; $reason = 'Complete exploration; all configured properties passed.'
        } elseif ($violations.Count) { $reason = 'Invariant violation: ' + ($violations -join ', ') }
    } elseif ($entry.kind -in @('mutation','witness')) {
        if ($exitCode -eq 12 -and !$toolError -and !$temporal -and $trace -and $violations.Count -eq 1 -and $violations[0] -eq $entry.expected) {
            $status = 'expected-counterexample'; $reason = "Detected $($entry.expected)."
        }
    } elseif ($entry.kind -eq 'assumption') {
        $config = Get-Content -LiteralPath (Join-Path $run $entry.config) -Raw
        $config = [regex]::Replace($config, '(?s)\(\*.*?\*\)', '')
        $config = [regex]::Replace($config, '(?m)\\\*.*$', '')
        $propertyBlocks = [regex]::Matches($config, '(?ms)^[ \t]*PROPERT(?:Y|IES)[ \t]+(?<body>.*?)(?=^[ \t]*(?:SPECIFICATION|INIT|NEXT|CONSTANTS?|INVARIANTS?|PROPERT(?:Y|IES)|CONSTRAINTS?|ACTION_CONSTRAINTS?|SYMMETRY|VIEW|ALIAS|CHECK_DEADLOCK|POSTCONDITION)[ \t]|\z)')
        $soleExpectedProperty = $propertyBlocks.Count -eq 1 -and $propertyBlocks[0].Groups['body'].Value.Trim() -ceq $entry.expected
        if ($exitCode -eq 13 -and !$toolError -and !$violations.Count -and $temporal -and $trace -and
            $soleExpectedProperty) {
            $status = 'expected-counterexample'; $reason = "Temporal counterexample for sole property $($entry.expected)."
        } elseif (!$soleExpectedProperty) {
            $reason = 'Assumption control must configure exactly one temporal property, matching its declared expectation.'
        }
    } else { throw "Unknown profile kind: $($entry.kind)" }
    $stateCount = [regex]::Match($log, '([\d,]+) states generated, ([\d,]+) distinct states found, ([\d,]+) states left on queue')
    if ($ModuleName -eq 'WaitOwnershipByTarget' -and $status -eq 'passed' -and
        $stateCount.Value -notmatch '^[\d,]+ states generated, [1-9][\d,]* distinct states found, 0 states left on queue$') {
        $status = 'inconclusive'
        $reason = 'Missing a completed target search with an empty state queue.'
    }
    $results.Add([ordered]@{
        profile = $entry.name; kind = $entry.kind; expected = $entry.expected; status = $status; reason = $reason
        exitCode = $exitCode; elapsedSeconds = [Math]::Round($watch.Elapsed.TotalSeconds,3)
        timeoutSeconds = $TimeoutSeconds; heapMb = $HeapMb; command = @($tools.Java) + $arguments
        configSha256 = (Get-FileHash (Join-Path $run $entry.config)).Hash
        stateCounts = $stateCount.Value; violatedProperties = $violations; temporalViolation = $temporal
        log = "$($entry.name)/tlc.log"
    })
    Write-Host "$($entry.name): $status ($($watch.Elapsed.TotalSeconds.ToString('F2'))s) $reason"
    [ordered]@{ sourceRevision = $revision; dirtyDiffSha256 = $dirtyHash; sourceManifest = 'source-manifest.json'; javaVersion = $tools.JavaVersion; tlcRelease = $tools.TlcRelease; jarSha256 = (Get-FileHash $tools.Jar).Hash; results = @($results.ToArray()) } |
        ConvertTo-Json -Depth 8 | Set-Content (Join-Path $OutputDirectory 'results.json')
}
Write-Host "Evidence: $OutputDirectory"
if (@($results | Where-Object { $_.status -in @('failed','inconclusive') }).Count) { exit 1 }
