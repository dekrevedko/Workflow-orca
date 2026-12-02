Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Stop-Qualification([string]$Code, [string]$Detail) {
    throw [IO.InvalidDataException]::new("[$Code] $Detail")
}
function Get-LfSha256([string]$Path) {
    $lf = ([char]10).ToString()
    $value = [IO.File]::ReadAllText($Path).Replace([Environment]::NewLine,$lf).Replace([char]13,[char]10)
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($value))).ToLowerInvariant()
}
function New-OrdinalSet([object[]]$Values) {
    $set = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($value in $Values) {
        if ([string]::IsNullOrWhiteSpace([string]$value) -or !$set.Add([string]$value)) {
            Stop-Qualification 'Identity.DuplicateOrEmpty' "Each identity must be unique and nonempty: '$value'."
        }
    }
    return ,$set
}
function Get-EphemeralSuiteRegistry([string]$Path) {
    $registry = [IO.File]::ReadAllText($Path) | ConvertFrom-Json
    if ($registry.schemaVersion -ne 1) { Stop-Qualification 'Registry.Schema' 'Expected schema 1.' }
    $ids = New-OrdinalSet @($registry.suites | ForEach-Object id)
    $required = @('E01','E02','E03','E04','E05','E06','E07','StartIdempotency','StartKeyRetirement')
    if (!$ids.SetEquals([string[]]$required)) { Stop-Qualification 'Registry.Cases' 'The exact nine reviewed suites are required.' }
    $modules=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $directories=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($suite in $registry.suites) {
        if(!$modules.Add([string]$suite.module) -or !$directories.Add([string]$suite.modelDirectory)) {
            Stop-Qualification 'Registry.Target' 'Distinct case IDs must qualify distinct modules and directories.'
        }
        if ($suite.modelDirectory -cnotmatch '^verification/tla/[a-z0-9-]+$' -or
            $suite.module -cnotmatch '^[A-Za-z][A-Za-z0-9_]*$' -or
            $suite.profilesSha256 -notmatch '^[a-fA-F0-9]{64}$' -or $suite.profileCount -lt 1 -or
            $suite.timeoutSeconds -lt 1 -or $suite.timeoutSeconds -gt 3600 -or
            $suite.heapMb -lt 128 -or $suite.heapMb -gt 4096) {
            Stop-Qualification 'Registry.Suite' "Invalid descriptor for '$($suite.id)'."
        }
        $workflow = if ($suite.id -clike 'E0*') { 'ephemeral-protocols' } else { 'start-idempotency' }
        if ($suite.workflow -cne $workflow) { Stop-Qualification 'Registry.Workflow' "Wrong workflow for '$($suite.id)'." }
    }
    return $registry
}
function Get-EphemeralReviewedProfiles([object]$Suite, [string]$ManifestPath) {
    $profiles = @([IO.File]::ReadAllText($ManifestPath) | ConvertFrom-Json)
    if ($profiles.Count -ne $Suite.profileCount -or !$profiles.Count) {
        Stop-Qualification 'Profiles.Count' "Expected $($Suite.profileCount) nonzero profiles."
    }
    $null = New-OrdinalSet @($profiles | ForEach-Object name)
    foreach ($entry in $profiles) {
        if ($entry.name -cnotmatch '^[A-Za-z0-9-]+$' -or $entry.config -cne ($entry.name + '.cfg')) {
            Stop-Qualification 'Profiles.ConfigBinding' "Profile '$($entry.name)' must own its identically named config."
        }
        if (@('normal','positive-control','witness','mutation') -cnotcontains $entry.kind) {
            Stop-Qualification 'Profiles.Kind' "Unknown kind '$($entry.kind)'."
        }
        $negative = @('witness','mutation') -ccontains $entry.kind
        if ($negative -eq [string]::IsNullOrWhiteSpace([string]$entry.expected)) {
            Stop-Qualification 'Profiles.Expectation' "Wrong expectation for '$($entry.name)'."
        }
        if (!(Test-Path -LiteralPath (Join-Path (Split-Path $ManifestPath) $entry.config) -PathType Leaf)) {
            Stop-Qualification 'Profiles.ConfigMissing' "Missing config '$($entry.config)'."
        }
    }
    if ((Get-LfSha256 $ManifestPath) -ine $Suite.profilesSha256) {
        Stop-Qualification 'Profiles.Digest' "Unreviewed manifest for '$($Suite.id)'."
    }
    return $profiles
}
function New-EphemeralEvidenceDirectory([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if (Test-Path -LiteralPath $full) { Stop-Qualification 'Output.Exists' "Choose a fresh nonexistent output path: '$full'." }
    $null = [IO.Directory]::CreateDirectory($full)
    return $full
}
function Assert-EphemeralRepositoryClean([string]$Repository) {
    $dirty = & git -C $Repository status --porcelain --untracked-files=normal
    if ($LASTEXITCODE -ne 0 -or $dirty) { Stop-Qualification 'Source.Dirty' 'Qualification requires a clean committed source tree.' }
    $revision = (& git -C $Repository rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $revision -notmatch '^[a-f0-9]{40}$') { Stop-Qualification 'Source.Revision' 'Cannot resolve current commit.' }
    return $revision
}
function Assert-EphemeralModelEvidence(
    [object[]]$Profiles, [object]$Document, [int]$NativeExitCode, [string]$ExpectedRevision) {
    if ($NativeExitCode -ne 0) { Stop-Qualification 'Native.Exit' "Runner exited $NativeExitCode." }
    if (!$Profiles.Count) { Stop-Qualification 'Evidence.Empty' 'No reviewed profiles.' }
    if ($Document.sourceRevision -cne $ExpectedRevision -or
        $Document.dirtyDiffSha256 -ine 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855') {
        Stop-Qualification 'Evidence.Source' 'Results must describe this frozen revision and an empty tracked diff.'
    }
    $rows = @($Document.results)
    $expected = New-OrdinalSet @($Profiles | ForEach-Object name)
    $actual = New-OrdinalSet @($rows | ForEach-Object profile)
    if (!$actual.SetEquals($expected)) { Stop-Qualification 'Evidence.Profiles' 'Missing or unregistered result profiles.' }
    foreach ($row in $rows) {
        $entry = @($Profiles | Where-Object name -CEQ $row.profile)[0]
        if ($row.kind -cne $entry.kind -or $row.expected -cne $entry.expected) {
            Stop-Qualification 'Evidence.Metadata' "Changed metadata for '$($row.profile)'."
        }
        $violations = @($row.violatedProperties)
        if($row.PSObject.Properties.Name -cnotcontains 'temporalViolation' -or $row.temporalViolation -isnot [bool]){Stop-Qualification 'Evidence.Metadata' 'Explicit Boolean temporal classification required.'}
        $temporal=[bool]$row.temporalViolation
        if (@('normal','positive-control') -ccontains $entry.kind) {
            if ($row.status -cne 'passed' -or $row.exitCode -ne 0 -or $temporal -or $violations.Count -ne 0 -or
                $row.stateCounts -cnotmatch '^[\d,]+ states generated, [1-9][\d,]* distinct states found, 0 states left on queue$') {
                Stop-Qualification 'Evidence.Normal' "No completed nonempty zero-queue proof for '$($row.profile)'."
            }
        } else {
            if ($row.status -cne 'expected-counterexample' -or $row.exitCode -ne 12 -or $temporal -or
                $violations.Count -ne 1 -or $violations[0] -cne $entry.expected) {
                Stop-Qualification 'Evidence.Counterexample' "Wrong or incomplete violation for '$($row.profile)'."
            }
        }
    }
}
function Assert-EphemeralTrx([string]$Path, [string[]]$RequiredNames, [int]$NativeExitCode) {
    if ($NativeExitCode -ne 0) { Stop-Qualification 'Native.Exit' "Test process exited $NativeExitCode." }
    $required = New-OrdinalSet $RequiredNames
    if (!$required.Count) { Stop-Qualification 'Trx.RequiredEmpty' 'Required test identities cannot be empty.' }
    [xml]$document = [IO.File]::ReadAllText($Path)
    $summaries = @($document.SelectNodes('//*[local-name()="ResultSummary"]'))
    if ($summaries.Count -ne 1 -or @('Completed','Passed') -cnotcontains $summaries[0].GetAttribute('outcome')) {
        Stop-Qualification 'Trx.Summary' 'The test run must be completed/passed, never aborted or failed.'
    }
    $summary=$summaries[0]
    $rows = @($document.SelectNodes('//*[local-name()="UnitTestResult"]'))
    if (!$rows.Count) { Stop-Qualification 'Trx.Empty' 'Zero test rows cannot qualify.' }
    $actual = New-OrdinalSet @($rows | ForEach-Object { $_.GetAttribute('testName') })
    foreach ($row in $rows) {
        if ($row.GetAttribute('outcome') -cne 'Passed') {
            Stop-Qualification 'Trx.Outcome' "Failed/skipped/non-passing row '$($row.GetAttribute('testName'))'."
        }
    }
    $counterBlocks = @($summary.SelectNodes('*[local-name()="Counters"]'))
    if ($counterBlocks.Count -ne 1) { Stop-Qualification 'Trx.Counters' 'Expected one run counter block.' }
    $counters=$counterBlocks[0]
    foreach ($key in @('total','executed','passed','error','failed','timeout','aborted','inconclusive',
        'passedButRunAborted','notRunnable','notExecuted','disconnected','warning','completed','inProgress','pending')) {
        $number = 0
        $wanted = if ($key -in @('total','executed','passed')) { $rows.Count } else { 0 }
        if (![int]::TryParse($counters.GetAttribute($key), [ref]$number) -or $number -ne $wanted) {
            Stop-Qualification 'Trx.Counters' "Counter '$key' disagrees with passed row identities."
        }
    }
    if (!$actual.IsSupersetOf($required)) { Stop-Qualification 'Trx.Missing' 'A reviewed test identity was not executed and passed.' }
    return [pscustomobject]@{ total=$rows.Count; passed=$rows.Count; required=$required.Count; extraPassed=$rows.Count-$required.Count;
        trxSha256=(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
}
function Invoke-EphemeralNative([string]$Executable, [string[]]$Arguments, [string]$WorkingDirectory,
    [string]$LogPath, [int]$TimeoutSeconds = 1200) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = (Get-Command $Executable -CommandType Application | Select-Object -First 1).Source
    $info.WorkingDirectory = $WorkingDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    # This lane qualifies current source/API. E06 separately retains exact feed evidence.
    $null = $info.Environment.Remove('ORCACORE_PUBLIC_API_PACKAGE_FEED')
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    try {
        if (!$process.Start()) { Stop-Qualification 'Native.Start' "Cannot start '$Executable'." }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $completed = $process.WaitForExit($TimeoutSeconds * 1000)
        if (!$completed) { $process.Kill($true); $process.WaitForExit() }
        [IO.File]::WriteAllText($LogPath, $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult(), [Text.UTF8Encoding]::new($false))
        if (!$completed) { Stop-Qualification 'Native.Timeout' "Timed out '$Executable'; incomplete work earns no credit." }
        return $process.ExitCode
    } finally { $process.Dispose() }
}
Export-ModuleMember -Function Get-LfSha256,Get-EphemeralSuiteRegistry,Get-EphemeralReviewedProfiles,New-EphemeralEvidenceDirectory,Assert-EphemeralRepositoryClean,Assert-EphemeralModelEvidence,Assert-EphemeralTrx,Invoke-EphemeralNative
