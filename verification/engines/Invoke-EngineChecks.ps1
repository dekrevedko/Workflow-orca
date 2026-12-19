#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ScratchRoot,
    [ValidateSet('Properties','Protocols','Schedules','Providers','Differential','All')][string]$Suite = 'All',
    [switch]$Extended
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$base = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchRoot)
$evidence = Join-Path $base ("run-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $evidence -Force | Out-Null
Write-Host "Evidence $evidence"

function Invoke-CheckedDotnet {
    param([string[]]$Arguments, [string]$Label, [string]$ExpectedFailure)
    $log = Join-Path $evidence "$Label.log"
    $lines = & dotnet @Arguments 2>&1 | ForEach-Object { $_.ToString() } | Tee-Object -FilePath $log
    $code = $LASTEXITCODE
    if ($ExpectedFailure) {
        if ($code -ne 1 -or !($lines -match '^Falsifiable,') -or !($lines -match '^Shrunk:') -or
            !($lines -match "^Label of failing property: .*$ExpectedFailure")) {
            $lines | Write-Host
            throw "Wrong control outcome for $Label"
        }
        Write-Host "$Label detected and reduced the intended mismatch"
    } else {
        if ($code -ne 0) { $lines | Write-Host; throw "$Label exited $code" }
        if ($Arguments[0] -eq 'run' -and !($lines -match '^Ok, passed [1-9]')) {
            throw "Missing FsCheck result for $Label"
        }
        $summary = if ($Arguments[0] -eq 'run') { $lines -match '^Ok, passed' } else { $lines | Select-Object -Last 1 }
        Write-Host "$Label $summary"
    }
}

function Test-GeneratedHistory {
    param([string]$Project, [string]$Mismatch, [string]$Mode)
    $label = "$Project$Mode"
    $command = @('run','--no-build','-c','Release','--project',"verification/engines/$Project",'--')
    if ($Mode) { $command += $Mode }
    Invoke-CheckedDotnet $command $label
    Invoke-CheckedDotnet ($command + '--negative-control') "$label-control" $Mismatch
    if ($Extended) {
        Invoke-CheckedDotnet ($command + @('--replay','971','31729')) "$label-alternate"
    }
}

Push-Location $root
try {
    $inputs = @(
        'verification/engines', 'verification/tla', 'src', '.github/workflows/engine-verification.yml',
        'Directory.Build.props', 'Directory.Packages.props', 'global.json',
        'tests/OrcaCore.ProviderCertification', 'tests/OrcaCore.Hosting.Tests/DagEventStoreProbe.cs',
        'tests/OrcaCore.TestSupport', 'tests/OrcaCore.DeveloperSurface.BehaviorContracts'
    )
    $info = [ordered]@{
        revision = git rev-parse HEAD
        changes = @(git status --porcelain -- $inputs)
        sdk = dotnet --version
        suite = $Suite
        extended = [bool]$Extended
        startedUtc = [datetime]::UtcNow
        status = 'running'
    }
    $manifest = Join-Path $evidence 'run.json'
    $info | ConvertTo-Json | Set-Content $manifest
    if ($Suite -in 'Properties','All') {
        foreach ($project in 'AppendProperties','LeaseProperties','WaitProperties','RecoveryProperties','StartProperties','ConfirmationProperties','RetentionProperties') {
            Invoke-CheckedDotnet @('build', "verification/engines/$project", '-c','Release') "$project-build"
        }
        Test-GeneratedHistory WaitProperties 'continuation deliveries differ'
        Test-GeneratedHistory WaitProperties 'did not restore the original active wait' '--rollback'
        Test-GeneratedHistory LeaseProperties 'attempt 2 in Claimed returned True'
        Test-GeneratedHistory AppendProperties 'divergent prefix 1' '--differential'
        Test-GeneratedHistory AppendProperties 'expected concurrency conflict'
        Test-GeneratedHistory AppendProperties 'Only the replacement may settle' '--competition'
        Test-GeneratedHistory RecoveryProperties 'retry did not reach the second wait'
        Test-GeneratedHistory StartProperties 'duplicate wait registration'
        Test-GeneratedHistory ConfirmationProperties 'accepted mismatched ticket'
        Test-GeneratedHistory RetentionProperties 'sweep at expiry: expected cleanup'
    }
    if ($Suite -in 'Protocols','All') {
        & "$PSScriptRoot/Invoke-ProtocolChecks.ps1" -EvidenceRoot "$evidence/models"
    }
    if ($Suite -in 'Schedules','All') {
        & "$PSScriptRoot/Invoke-CoyoteProbe.ps1" -ScratchRoot $evidence |
            Tee-Object -FilePath "$evidence/schedules.log"
    }
    if ($Suite -in 'Providers','Differential','All') {
        $command = @('run','-c','Release','--project','verification/engines/AppendProperties','--','--databases')
        Invoke-CheckedDotnet ($command + '--differential') 'database-differential'
    }
    if ($Suite -in 'Providers','All') {
        Invoke-CheckedDotnet $command 'database-append'
        Invoke-CheckedDotnet ($command + '--competition') 'database-competition'
        if ($Extended) {
            Invoke-CheckedDotnet ($command + @('--replay','971','31729')) 'database-append-alternate'
            Invoke-CheckedDotnet ($command + @('--differential','--replay','971','31729')) 'database-differential-alternate'
            Invoke-CheckedDotnet ($command + @('--competition','--replay','971','31729')) 'database-competition-alternate'
        }
    }
    $info.status = 'passed'
}
finally {
    if ($manifest) {
        if ($info.status -ne 'passed') { $info.status = 'failed' }
        $info.finishedUtc = [datetime]::UtcNow
        $info | ConvertTo-Json | Set-Content $manifest
    }
    Pop-Location
}

# A successful expected-failure control can leave a nonzero native exit code.
exit 0
