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
    $projectionPath=Join-Path $repo 'verification/tla/durable-coverage/probes/D07/core-name-successor.json'
    if((Get-LfSha256 $projectionPath) -cne 'a81faf7db6ce3a6cf0c92d6eaabf5139afc498568fb64965c950d6805b623d9b'){throw 'Unreviewed current Core name projection'}
    $projection=Get-Content $projectionPath -Raw | ConvertFrom-Json
    if($projection.schemaVersion -ne 1 -or $projection.suite -cne 'core' -or $projection.requiredNamesCount -ne 408 -or @($projection.replacements).Count -ne 2){throw 'Unknown exact two-row projection'}
    function NameDigest([string[]]$Names){
        $ordered=[string[]]$Names.Clone(); [Array]::Sort($ordered,[StringComparer]::Ordinal)
        return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(([string]::Join("`n",$ordered)+"`n")))).ToLowerInvariant()
    }
    $coreNames=[string[]]$required.core.names
    if((NameDigest $coreNames) -cne $projection.historical.namesSha256){throw 'Core predecessor name authority changed'}
    foreach($pair in $projection.replacements){
        if(@($coreNames | Where-Object {$_ -ceq $pair.old}).Count -ne 1 -or @($coreNames | Where-Object {$_ -ceq $pair.new}).Count -ne 0){throw 'Ambiguous Core identity successor'}
        $coreNames=[string[]]@($coreNames | ForEach-Object {if($_ -ceq $pair.old){$pair.new}else{$_}})
    }
    if((NameDigest $coreNames) -cne $projection.successor.namesSha256){throw 'Core successor differs from reviewed native discovery'}
    if(@($required.ephemeral.names).Count -ne 691 -or $coreNames.Count -ne 408){throw 'Unknown full current engine/Core discovery'}
    # Extend the verified D07 projection without replacing any historical case.
    $required.core.names = [string[]]($coreNames + @(
        'OrcaCore.Core.Tests.Serialization.FixedWorkflowValueCodecCollectionTests.FixedCodec_RejectsUnpairedSurrogatesWithoutCollapsingValidInputs'
        'OrcaCore.Core.Tests.Serialization.FixedWorkflowValueCodecCollectionTests.LocalDateTimeRequiresMatchingZoneRulesWhileUtcAndExplicitOffsetsReplay'
    ))
    $coreDigest = NameDigest $required.core.names
    if ($coreDigest -cne '8215a9219f618915c2256e04af11545958902e780e3ccebd526ff62f9a21dedc') {
        throw 'Core discovery differs from D07 plus the RC2 text and zone regressions.'
    }
    $record['coreNamesSha256'] = $coreDigest
    # Keep E07 immutable. Require its full inventory plus both RC2 timer regressions.
    $timerTest = 'OrcaCore.Engine.Ephemeral.Tests.Timers.EphemeralTimerTests.EarlyOneShotCallback_RearmsUntilUtcDeadlineWithoutAnotherWorkflow'
    $longDelayTest = 'OrcaCore.Engine.Ephemeral.Tests.Timers.EphemeralTimerTests.Issue112_LongDelayRearmsUntilTheAbsoluteDeadline'
    $required.ephemeral.names = [string[]](@($required.ephemeral.names) + $timerTest + $longDelayTest)
    $ephemeralDigest = NameDigest $required.ephemeral.names
    if ($ephemeralDigest -cne '78831f89b19f24a66e85ba439717c69b05a22c99cd71038ecafcd629a2cc412d') {
        throw 'Ephemeral discovery differs from E07 plus both RC2 timer regressions.'
    }
    $record['ephemeralNamesSha256'] = $ephemeralDigest
    $record['nameProjectionSha256']=Get-LfSha256 $projectionPath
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
        if($summary.total -ne $names.Count -or $summary.extraPassed -ne 0){throw 'D07 requires exact current discovery, with no extra or skipped rows'}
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
