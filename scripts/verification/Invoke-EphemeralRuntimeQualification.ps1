[CmdletBinding()]
param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$OutputDirectory) { $OutputDirectory = '.codex-run/ephemeral-runtime/' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff') }
$output = New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$record = [ordered]@{ status='incomplete'; sourceRevision=$null; sdkVersion=$null; requiredEvidenceSha256=$null;
    packageFeed='not-used; exact E06 feed qualification remains historical'; checks=@(); error=$null }
try {
    $revision = Assert-EphemeralRepositoryClean $repo
    $record.sourceRevision = $revision
    $registry = Get-EphemeralSuiteRegistry (Join-Path $repo 'verification/tla/ephemeral-coverage/qualification-suites.json')
    if ($registry.runtimeEvidence -cne 'verification/tla/ephemeral-coverage/E07-evidence.json') { throw 'Unknown required test-name authority.' }
    $requiredPath = Join-Path $repo $registry.runtimeEvidence
    $record.requiredEvidenceSha256 = Get-LfSha256 $requiredPath
    if ($record.requiredEvidenceSha256 -ine $registry.runtimeEvidenceSha256) { throw 'Required evidence record is unreviewed.' }
    $required = ([IO.File]::ReadAllText($requiredPath) | ConvertFrom-Json).runtime
    $required | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'required-test-names.json') -Encoding utf8
    $sdkLog=Join-Path $output 'sdk-version.log'
    if((Invoke-EphemeralNative 'dotnet' @('--version') $repo $sdkLog) -ne 0){throw 'Cannot resolve SDK version.'}
    $record.sdkVersion=[IO.File]::ReadAllText($sdkLog).Trim()
    foreach ($operation in @('restore','build')) {
        $arguments = if ($operation -eq 'restore') { @('restore','OrcaCore.slnx','--nologo') }
                     else { @('build','OrcaCore.slnx','-c','Release','--no-restore','--nologo') }
        $exitCode = Invoke-EphemeralNative 'dotnet' $arguments $repo (Join-Path $output "$operation.log")
        if ($exitCode -ne 0) { throw "$operation exited $exitCode." }
    }
    foreach ($target in @(
        @{ name='ephemeral'; project='tests/OrcaCore.Engine.Ephemeral.Tests' },
        @{ name='core'; project='tests/OrcaCore.Core.Tests' },
        @{ name='guards'; project='tests/OrcaCore.DeveloperSurface.Guards' })) {
        $name = $target.name
        $names = [string[]]$required.$name.names
        $resultsDirectory = Join-Path $output $name
        $arguments = @('test',$target.project,'-c','Release','--no-build','--no-restore','--logger',"trx;LogFileName=$name.trx",'--results-directory',$resultsDirectory)
        if ($name -eq 'guards') {
            $filter = [string]::Join('|',@($names | ForEach-Object { "FullyQualifiedName=$_" }))
            $arguments += @('--filter',$filter)
        }
        $exitCode = Invoke-EphemeralNative 'dotnet' $arguments $repo (Join-Path $output "$name.log")
        $summary = Assert-EphemeralTrx (Join-Path $resultsDirectory "$name.trx") $names $exitCode
        $record.checks += [ordered]@{ name=$name; nativeExitCode=$exitCode; rows=$summary }
        Write-Host "$name passed $($summary.required) required and $($summary.extraPassed) additional rows."
    }
    if ((Assert-EphemeralRepositoryClean $repo) -cne $revision) { throw 'Source revision changed during qualification.' }
    $record.status = 'passed'
} catch {
    $record.error = $_.Exception.Message
    throw
} finally {
    $record | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'runtime-qualification.json') -Encoding utf8
}
